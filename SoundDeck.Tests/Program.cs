// Run with no arguments for the offline tests, or "devices", or
// "live <cableDeviceId> <headsetDeviceId>" to test real streams between two outputs.
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundDeck;
using SoundDeck.Audio;

int failed = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
    if (!ok) failed++;
}

float[] Tone(double hz, double seconds, float amp = 0.25f)
{
    var s = new float[(int)(Fmt.Rate * seconds) * 2];
    for (int i = 0; i < s.Length / 2; i++) s[2 * i] = s[2 * i + 1] = amp * (float)Math.Sin(2 * Math.PI * hz * i / Fmt.Rate);
    return s;
}

// Amplitude of one frequency in the left channel (Goertzel over 100 ms blocks, median).
double Level(float[] s, double hz)
{
    const int n = Fmt.Rate / 10;
    var levels = new List<double>();
    for (int b = 0; (b + 1) * n * 2 <= s.Length; b++)
    {
        double re = 0, im = 0;
        for (int i = 0; i < n; i++)
        {
            double a = 2 * Math.PI * hz * i / Fmt.Rate, x = s[(b * n + i) * 2];
            re += x * Math.Cos(a); im += x * Math.Sin(a);
        }
        levels.Add(2 * Math.Sqrt(re * re + im * im) / n);
    }
    levels.Sort();
    return levels.Count == 0 ? 0 : levels[levels.Count / 2];
}

if (args is ["devices"])
{
    using var d = new DeviceService();
    foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        foreach (var x in d.List(flow)) Console.WriteLine($"{flow}\t{x.Name}\t{x.Id}{(x.Id == d.DefaultId(flow) ? "\tDEFAULT" : "")}");
    return 0;
}

if (args is ["sessions"])
{
    using var e = new MMDeviceEnumerator();
    foreach (var d in e.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
        for (int i = 0; i < d.AudioSessionManager.Sessions.Count; i++)
        {
            var x = d.AudioSessionManager.Sessions[i];
            string name; try { name = Process.GetProcessById((int)x.GetProcessID).ProcessName; } catch { name = "?"; }
            Console.WriteLine($"{d.FriendlyName}\t{name}\t{x.State}");
        }
    return 0;
}

// Compares the mic with what comes out of the cable. Audio stays in memory and is never saved.
if (args is ["mic", var micId, var cableIn, var cableOutId, var quietOut])
{
    using var e = new MMDeviceEnumerator();
    using var engine = new MixerEngine(micId, quietOut, cableIn);
    Thread.Sleep(2500);
    var clock = Stopwatch.StartNew();
    (WasapiCapture, List<float>, Func<double>) Listen(string id)
    {
        var got = new List<float>(); double start = -1;
        var dev = e.GetDevice(id);
        var cap = dev.DataFlow == DataFlow.Capture ? new WasapiCapture(dev, true, 20) : new WasapiLoopbackCapture(dev);
        cap.WaveFormat = Fmt.Wave;
        cap.DataAvailable += (_, a) =>
        {
            if (a.BytesRecorded == 0) return;
            var f = MemoryMarshal.Cast<byte, float>(a.Buffer.AsSpan(0, a.BytesRecorded));
            if (start < 0) start = clock.Elapsed.TotalSeconds - f.Length / 2.0 / Fmt.Rate;
            for (int i = 0; i < f.Length; i += 2) got.Add(f[i]);
        };
        cap.StartRecording();
        return (cap, got, () => start);
    }
    var (c1, direct, t1) = Listen(micId);
    var (c2, cable, t2) = Listen(cableOutId);

    Thread.Sleep(5000);
    c1.StopRecording(); c2.StopRecording(); Thread.Sleep(300);

    int from = Fmt.Rate, n = Fmt.Rate; // one second of mic, starting one second in
    (double, int) Match(List<float> cable, double start)
    {
    int shift = (int)((t1() - start) * Fmt.Rate);
    double best = 0; int bestLag = 0;
    var scores = new double[Fmt.Rate / 2];
    Parallel.For(0, scores.Length, lag =>
    {
        double xy = 0, xx = 0, yy = 0;
        for (int i = 0; i < n; i++)
        {
            int j = from + i + shift + lag;
            if (j < 0 || j >= cable.Count) return;
            double x = direct[from + i], y = cable[j];
            xy += x * y; xx += x * x; yy += y * y;
        }
        scores[lag] = xy / Math.Sqrt(xx * yy + 1e-20);
    });
    for (int i = 0; i < scores.Length; i++) if (scores[i] > best) (best, bestLag) = (scores[i], i);
    return (best, bestLag);
    }
    var (best, bestLag) = Match(cable, t2());
    double Rms(List<float> s) => Math.Sqrt(s.Skip(from).Take(n).Average(v => (double)v * v));
    Check("mic comes out of CABLE Output", best > 0.7, $"match {best:F2}, mic rms {Rms(direct):F5}, cable rms {Rms(cable):F5}");
    Check("added delay under 150 ms", best > 0.7 && bestLag < 0.15 * Fmt.Rate, $"about {bestLag * 1000 / Fmt.Rate} ms");
    return failed;
}

if (args is ["moved", var oldDevice, var newDevice, var how])
{
    // An app that played to the cable, then switched to another output.
    using var e = new MMDeviceEnumerator();
    using var a = new WasapiOut(e.GetDevice(oldDevice), AudioClientShareMode.Shared, true, 50);
    using var b = new WasapiOut(e.GetDevice(newDevice), AudioClientShareMode.Shared, true, 50);
    a.Init(new ClipPlayer2(Tone(1500, 1))); a.Play(); Thread.Sleep(300); if (how == "stop") a.Stop(); else a.Pause();
    b.Init(new ClipPlayer2(Tone(1500, 1))); b.Play();
    Thread.Sleep(8000);
    return 0;
}

if (args is ["tone", var toneDevice, var hz, var secs])
{
    using var e = new MMDeviceEnumerator();
    using var o = new WasapiOut(e.GetDevice(toneDevice), AudioClientShareMode.Shared, true, 50);
    o.Init(new ClipPlayer2(Tone(double.Parse(hz), 1)));
    o.Play();
    Thread.Sleep(int.Parse(secs) * 1000);
    return 0;
}

if (args is ["live", var cableId, var headId, ..])
{
    using var e = new MMDeviceEnumerator();
    float[] Record(string id, double seconds)
    {
        // With a fourth argument, listen on the cable's microphone side, as Discord would.
        var device = e.GetDevice(id == cableId && args.Length > 3 ? args[3] : id);
        using var cap = device.DataFlow == DataFlow.Capture ? new WasapiCapture(device, true, 20) : new WasapiLoopbackCapture(device);
        cap.WaveFormat = Fmt.Wave;
        var got = new List<float>();
        cap.DataAvailable += (_, a) => { lock (got) got.AddRange(MemoryMarshal.Cast<byte, float>(a.Buffer.AsSpan(0, a.BytesRecorded))); };
        cap.StartRecording();
        Thread.Sleep((int)(seconds * 1000));
        cap.StopRecording();
        lock (got) return got.ToArray();
    }

    EngineState? state = null;
    // The mic is muted, so nothing said in the room is recorded or passed on.
    using var engine = new MixerEngine(null, headId, cableId) { MicMuted = true };
    engine.StateChanged += s => state = s;
    using var other = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["tone", cableId, "1000", "25"]) { UseShellExecute = false })!;
    Thread.Sleep(4000);
    Check("engine opened", state is { CableRunning: true, Problem: null }, state?.Problem ?? "");
    Check("mic stream running", engine.TakeMicPeak() > 0, "(level only)");
    var app = state?.Apps.FirstOrDefault(a => a.Pid == other.Id);
    Check("routed app listed, SoundDeck itself not", app != null && state!.Apps.All(a => a.Pid != Environment.ProcessId), string.Join(", ", state?.Apps.Select(a => a.Name) ?? []));
    Check("routed app captured", app is { Error: null }, app?.Error ?? "");

    engine.Play(new Clip(Tone(600, 30)));
    Thread.Sleep(300);
    float[] cable = [], head = [];
    void Both() { var t = Task.Run(() => cable = Record(cableId, 2)); head = Record(headId, 2); t.Wait(); }
    string Show(float[] s) => $"clip={Level(s, 600):F3} app={Level(s, 1000):F3}";

    Both();
    Check("cable carries clip and app", Level(cable, 600) > 0.1 && Level(cable, 1000) > 0.1, Show(cable));
    Check("headset carries clip and app", Level(head, 600) > 0.1 && Level(head, 1000) > 0.1, Show(head));

    engine.MonitorOn = false; Thread.Sleep(300); Both();
    Check("toggle off: headset quiet", Level(head, 600) < 0.005 && Level(head, 1000) < 0.005, Show(head));
    Check("toggle off: cable unaffected", Level(cable, 600) > 0.1 && Level(cable, 1000) > 0.1, Show(cable));

    engine.MonitorOn = true; engine.SetAppVolume((uint)other.Id, 0.5f); Thread.Sleep(500); Both();
    Check("app volume halves app on both", Level(cable, 1000) is > 0.05 and < 0.2 && Level(head, 1000) is > 0.05 and < 0.2, $"cable {Show(cable)} / headset {Show(head)}");
    engine.SetAppVolume((uint)other.Id, 1f);

    engine.StopClips(); Thread.Sleep(300); Both();
    Check("stop all silences clip only", Level(cable, 600) < 0.005 && Level(cable, 1000) > 0.1, Show(cable));

    other.Kill(); Thread.Sleep(3000);
    Check("closed app leaves the list", state!.Apps.All(a => a.Pid != other.Id));
    engine.Play(new Clip(Tone(600, 5))); Thread.Sleep(300); Both();
    Check("clips still work afterwards", Level(cable, 600) > 0.1 && Level(head, 600) > 0.1, Show(head));
    int elapsed = (int)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds;
    Check("mic stream has no dropouts", engine.MicGlitches <= 1, $"{engine.MicGlitches} in about {elapsed} s");
    engine.StopClips();
    foreach (var way in new[] { "stop", "pause" }) // "pause" keeps the cable open but silent
    {
        using var moved = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["moved", cableId, headId, way]) { UseShellExecute = false })!;
        Thread.Sleep(3500); Both();
        Check($"app moved off the cable is not doubled ({way})", Math.Abs(Level(head, 1500) - 0.25) < 0.02, $"{Level(head, 1500):F3}");
        moved.Kill(); moved.WaitForExit();
    }
    Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
    return failed;
}

// Offline tests
{
    var bus = new MixBus();
    var a = new ClipPlayer(); var b = new ClipPlayer();
    float gainB = 0.5f;
    bus.Add(new MixSource(a, () => 1f)); bus.Add(new MixSource(b, () => gainB));
    a.Play(new Clip(Tone(600, 2))); b.Play(new Clip(Tone(1000, 2)));
    var o = new float[Fmt.Ms(1000)];
    bus.Read(o, 0, o.Length);
    Check("mix sums sources with volume", Math.Abs(Level(o, 600) - 0.25) < 0.01 && Math.Abs(Level(o, 1000) - 0.125) < 0.01, $"{Level(o, 600):F3} {Level(o, 1000):F3}");

    for (int i = 0; i < 6; i++) a.Play(new Clip(Tone(600, 1, 0.8f)));
    bus.Read(o, 0, o.Length);
    Check("limiter prevents clipping", o.Max(v => Math.Abs(v)) <= 0.971f && o.Max(v => Math.Abs(v)) > 0.9f, $"peak {o.Max(v => Math.Abs(v)):F3}");
    Check("finished clips are released", a.Playing == 0, $"{a.Playing}");
    bus.Read(o, 0, o.Length);
    Check("bus keeps running when idle", bus.Read(o, 0, o.Length) == o.Length);

    var quiet = new Clip(Tone(600, 1)) { Volume = 0.2f };
    a.Play(quiet); a.Read(o, 0, o.Length);
    Check("per-clip volume", Math.Abs(Level(o, 600) - 0.05) < 0.005, $"{Level(o, 600):F3}");
}
{
    var ring = new RingInput();
    var chunk = new float[Fmt.Ms(10)]; var o = new float[Fmt.Ms(10)];
    Array.Fill(chunk, 1f);
    ring.Write(chunk.AsSpan(0, chunk.Length / 2)); ring.Read(o, 0, o.Length);
    Check("ring waits for a cushion", o[0] == 0);
    ring.Write(chunk); ring.Write(chunk); ring.Read(o, 0, o.Length);
    Check("ring plays once filled", o.All(x => x == 1f));
    for (int i = 0; i < 60; i++) ring.Write(chunk);
    int left = 0;
    do { ring.Read(o, 0, o.Length); left++; } while (o[^1] == 1f && left < 200);
    Check("ring drops a long backlog", left <= 5, $"{left * 10} ms left");
}
{
    var dir = Directory.CreateTempSubdirectory("sounddeck").FullName;
    var wav = Path.Combine(dir, "a.wav");
    using (var w = new WaveFileWriter(wav, new WaveFormat(44100, 16, 1)))
        w.WriteSamples(Enumerable.Range(0, 44100).Select(i => 0.5f * (float)Math.Sin(2 * Math.PI * 600 * i / 44100)).ToArray(), 0, 44100);
    var c = Clip.Load(wav);
    Check("44.1 kHz mono WAV", Math.Abs(c.Length.TotalSeconds - 1) < 0.02 && Math.Abs(Level(c.Samples, 600) - 0.5) < 0.02, $"{c.Length.TotalSeconds:F3}s {Level(c.Samples, 600):F3}");

    var mp3 = Path.Combine(dir, "a.mp3");
    using (var r = new WaveFileReader(wav)) MediaFoundationEncoder.EncodeToMp3(r, mp3);
    c = Clip.Load(mp3);
    Check("MP3", Math.Abs(Level(c.Samples, 600) - 0.5) < 0.05, $"{c.Length.TotalSeconds:F3}s {Level(c.Samples, 600):F3}");

    var file = Path.Combine(dir, "sub", "settings.json");
    new Settings { MicId = "m", MicVolume = 0.3, Clips = [new() { Path = wav, Name = "Tëst", Volume = 0.4 }] }.Save(file);
    var s = Settings.Load(file);
    Check("settings round trip", s is { MicId: "m", MicVolume: 0.3, Clips: [{ Name: "Tëst", Volume: 0.4 }] });
    File.WriteAllText(file, "{broken");
    Check("damaged settings are kept aside", Settings.Load(file).Clips.Count == 0 && File.Exists(file + ".bad"));
    Directory.Delete(dir, true);
}
{
    DeviceInfo D(string n, string h) => new(n, n, h);
    const string vb = "VB-Audio Virtual Cable";
    var x16 = D("CABLE In 16ch (VB-Audio Virtual Cable)", vb);
    var std = D("CABLE Input (VB-Audio Virtual Cable)", vb);
    var hx = D("Headphones (HyperX Cloud III)", "HyperX Cloud III");
    Check("finds CABLE Input, not the 16ch twin", DeviceService.FindCable([hx, x16, std]) == std);
    Check("finds a renamed cable", DeviceService.FindCable([x16, D("My mix", vb)])?.Name == "My mix");
    Check("no cable", DeviceService.FindCable([hx]) == null);
    Check("prefers HyperX", DeviceService.Preferred([std, hx], std.Id) == hx.Id);
}
Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
return failed;

sealed class ClipPlayer2(float[] loop) : ISampleProvider
{
    private int _pos;
    public WaveFormat WaveFormat => Fmt.Wave;
    public int Read(float[] b, int o, int n)
    {
        for (int i = 0; i < n; i++) { b[o + i] = loop[_pos]; _pos = (_pos + 1) % loop.Length; }
        return n;
    }
}
