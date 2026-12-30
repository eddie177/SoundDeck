using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundDeck.Audio;

public sealed record EngineState(
    List<DeviceInfo> Mics, List<DeviceInfo> Outputs, string? MicId, string? HeadsetId,
    bool CableFound, bool CableRunning, List<RoutedApp> Apps, string? Problem);

/// <summary>
/// Owns every audio stream. All device work happens on one MTA thread, because the Windows audio
/// objects cannot be passed to the window's thread.
/// </summary>
public sealed class MixerEngine : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private readonly string? _cableOverride;
    private readonly MixBus _cableBus = new(), _headBus = new();
    private readonly ClipPlayer _cableClips = new(), _headClips = new();
    private MixSource? _micSource;
    private RingInput? _micRing;

    private DeviceService _devices = null!;
    private RoutedApps _apps = null!;
    private MMDevice? _cable, _head, _mic;
    private WasapiOut? _cableOut, _headOut;
    private WasapiCapture? _micIn;
    private string? _micId, _headId;
    private volatile bool _faulted, _devicesChanged = true, _cableLive, _headLive;
    private string? _problem;
    private long _retryAt;
    private float _micPeak;

    public volatile float MicVolume = 1f, MonitorVolume = 1f;
    public volatile bool MicMuted, MonitorOn = true;

    /// <summary>Raised on the audio thread, about once a second and after changes.</summary>
    public event Action<EngineState>? StateChanged;

    /// <param name="cableOverride">Device to use in place of VB-CABLE. For tests.</param>
    public MixerEngine(string? micId, string? headsetId, string? cableOverride = null)
    {
        (_micId, _headId, _cableOverride) = (micId, headsetId, cableOverride);
        _thread = new Thread(Run) { IsBackground = true, Name = "Audio engine" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public float TakeMicPeak() => Interlocked.Exchange(ref _micPeak, 0f);
    public int MicGlitches => _micRing?.Glitches ?? 0;
    public float TakeCablePeak() => _cableBus.TakePeak();

    public void SelectMic(string id) => Post(() => { _micId = id; Restart(); });
    public void SelectHeadset(string id) => Post(() => { _headId = id; Restart(); });
    public void SetAppVolume(uint pid, float v) => Post(() => { if (_cable != null) RoutedApps.SetVolume(_cable, pid, v); });

    public void Play(Clip clip)
    {
        if (_cableLive) _cableClips.Play(clip);
        if (_headLive) _headClips.Play(clip);
    }

    public void StopClips() { _cableClips.StopAll(); _headClips.StopAll(); }

    private void Post(Action a) { if (!_work.IsAddingCompleted) _work.Add(a); }

    private float MonitorGain() => MonitorOn ? MonitorVolume : 0f;

    private void Run()
    {
        _devices = new DeviceService();
        _devices.Changed += () => _devicesChanged = true;
        _apps = new RoutedApps(_headBus, MonitorGain);
        _cableBus.Add(new MixSource(_cableClips, () => 1f));
        _headBus.Add(new MixSource(_headClips, MonitorGain));

        var nextTick = Environment.TickCount64;
        while (!_work.IsCompleted)
        {
            int wait = (int)Math.Clamp(nextTick - Environment.TickCount64, 0, 1000);
            Action job = Tick;
            if (_work.TryTake(out var queued, wait)) job = queued;
            else nextTick = Environment.TickCount64 + 1000;
            try { job(); }
            catch (Exception e) { _problem = e.Message; _faulted = true; }
        }
        Close();
        _apps.Dispose();
        _devices.Dispose();
    }

    private void Tick()
    {
        var mics = _devices.List(DataFlow.Capture);
        var outputs = _devices.List(DataFlow.Render);
        var cable = _cableOverride != null
            ? outputs.FirstOrDefault(d => d.Id == _cableOverride)
            : DeviceService.FindCable(outputs);
        mics.RemoveAll(DeviceService.IsCable);
        outputs.RemoveAll(d => DeviceService.IsCable(d) || d.Id == cable?.Id);

        _micId ??= DeviceService.Preferred(mics, _devices.DefaultId(DataFlow.Capture));
        _headId ??= DeviceService.Preferred(outputs, _devices.DefaultId(DataFlow.Render));

        if (_devicesChanged || _faulted)
        {
            _devicesChanged = false;
            bool same = _mic?.ID == mics.Find(d => d.Id == _micId)?.Id
                     && _head?.ID == outputs.Find(d => d.Id == _headId)?.Id
                     && _cable?.ID == cable?.Id;
            if (!same || _faulted)
            {
                Close();
                _faulted = false;
                _retryAt = 0;
            }
        }

        // A device that will not open is retried alone, so the others keep playing.
        if (Environment.TickCount64 >= _retryAt)
        {
            _retryAt = Environment.TickCount64 + 3000;
            _problem = null;
            if (_cable == null && cable != null) TryOpen("the virtual cable", () => OpenCable(cable.Id));
            if (_head == null && outputs.Exists(d => d.Id == _headId)) TryOpen("the headset", () => OpenHeadset(_headId!));
            if (_mic == null && mics.Exists(d => d.Id == _micId)) TryOpen("the microphone", () => OpenMic(_micId!));
        }

        List<RoutedApp> apps = [];
        if (_cable != null && _cableLive) apps = _apps.Refresh(_cable, _head);

        StateChanged?.Invoke(new EngineState(mics, outputs, _micId, _headId, cable != null, _cableLive, apps, _problem));
    }

    private void Restart() { _faulted = true; Tick(); }

    private void TryOpen(string what, Action open)
    {
        try { open(); }
        catch (Exception e) { _problem = $"Could not open {what}: {e.Message}"; }
    }

    private void OpenCable(string id)
    {
        var device = _devices.Open(id);
        _cableOut = OpenOutput(device, _cableBus);
        _cable = device;
        _cableLive = true;
    }

    private void OpenHeadset(string id)
    {
        var device = _devices.Open(id);
        _headOut = OpenOutput(device, _headBus);
        _head = device;
        _headLive = true;
    }

    private WasapiOut OpenOutput(MMDevice device, MixBus bus)
    {
        var o = new WasapiOut(device, AudioClientShareMode.Shared, true, 20);
        try
        {
            o.PlaybackStopped += (_, e) => { if (e.Exception != null) _faulted = true; };
            o.Init(bus);
            o.Play();
            return o;
        }
        catch { o.Dispose(); throw; }
    }

    private void OpenMic(string id)
    {
        var device = _devices.Open(id);
        var ring = new RingInput();
        var input = new WasapiCapture(device, true, 20) { WaveFormat = Fmt.Wave };
        input.DataAvailable += (_, e) =>
        {
            var s = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
            ring.Write(s);
            float peak = 0;
            foreach (var x in s) peak = Math.Max(peak, Math.Abs(x));
            if (peak > _micPeak) _micPeak = peak;
        };
        input.RecordingStopped += (_, e) => { if (e.Exception != null) _faulted = true; };
        try { input.StartRecording(); }
        catch { input.Dispose(); throw; }
        (_mic, _micIn, _micRing) = (device, input, ring);
        _micSource = new MixSource(ring, () => MicMuted ? 0f : MicVolume);
        _cableBus.Add(_micSource);
    }

    private void Close()
    {
        _cableLive = _headLive = false;
        _apps.Dispose(); // drops the captures; it fills again on the next refresh
        StopClips();
        if (_micSource != null) _cableBus.Remove(_micSource);
        _micSource = null;
        foreach (IDisposable? d in new IDisposable?[] { _micIn, _cableOut, _headOut, _mic, _cable, _head })
        {
            try { d?.Dispose(); }
            catch (Exception) { /* unplugged devices can fail to close */ }
        }
        (_micIn, _cableOut, _headOut, _mic, _cable, _head) = (null, null, null, null, null, null);
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(5000);
    }
}
