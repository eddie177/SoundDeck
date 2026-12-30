using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundDeck.Audio;

public sealed record RoutedApp(uint Pid, string Name, float Volume, string? Error);

/// <summary>
/// Watches which apps are playing to the cable and captures each one for the headset.
/// Use only from the audio thread.
/// </summary>
public sealed class RoutedApps(MixBus headset, Func<float> gain) : IDisposable
{
    private sealed record Tap(ProcessLoopback Capture, MixSource Source);
    private readonly Dictionary<uint, Tap> _taps = [];
    private readonly Dictionary<uint, string> _names = [];

    public List<RoutedApp> Refresh(MMDevice cable, MMDevice? headsetDevice)
    {
        var volumes = new Dictionary<uint, float>();
        // Active only: an app moved off the cable leaves an idle session behind, and capturing it
        // would play its sound in the headset twice.
        ForEachSession(cable, (pid, s) =>
        {
            if (s.State == AudioSessionState.AudioSessionStateActive) volumes[pid] = s.SimpleAudioVolume.Volume;
        });

        // Capture covers everything an app plays, on any device. If it also plays straight to the
        // headset, you already hear it.
        var direct = new HashSet<uint>();
        if (headsetDevice != null)
            ForEachSession(headsetDevice, (pid, s) =>
            {
                if (s.State == AudioSessionState.AudioSessionStateActive) direct.Add(pid);
            });

        var wanted = volumes.Keys.Except(direct).ToList();
        foreach (var gone in _taps.Keys.Except(wanted).ToList()) Drop(gone);
        foreach (var pid in wanted.Except(_taps.Keys).ToList())
        {
            var capture = new ProcessLoopback(pid);
            var source = new MixSource(capture.Output, gain);
            headset.Add(source);
            _taps[pid] = new Tap(capture, source);
        }
        foreach (var pid in volumes.Keys) if (!_names.ContainsKey(pid)) _names[pid] = NameOf(pid);
        foreach (var pid in _names.Keys.Except(volumes.Keys).ToList()) _names.Remove(pid);
        return volumes.Select(v => new RoutedApp(v.Key, _names[v.Key], v.Value, _taps.GetValueOrDefault(v.Key)?.Capture.Error))
            .OrderBy(a => a.Name).ToList();
    }

    public static void SetVolume(MMDevice cable, uint pid, float volume) =>
        ForEachSession(cable, (p, s) => { if (p == pid) s.SimpleAudioVolume.Volume = Math.Clamp(volume, 0f, 1f); });

    private static void ForEachSession(MMDevice device, Action<uint, AudioSessionControl> action)
    {
        var manager = device.AudioSessionManager;
        manager.RefreshSessions();
        var sessions = manager.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            using var s = sessions[i];
            if (s.State == AudioSessionState.AudioSessionStateExpired || s.IsSystemSoundsSession) continue;
            uint pid = s.GetProcessID;
            if (pid != 0 && pid != (uint)Environment.ProcessId) action(pid, s);
        }
    }

    private static string NameOf(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            try
            {
                var d = p.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(d)) return d;
            }
            catch (Exception) { /* protected process: use the plain name */ }
            return p.ProcessName;
        }
        catch (Exception) { return $"App {pid}"; }
    }

    private void Drop(uint pid)
    {
        headset.Remove(_taps[pid].Source);
        _taps[pid].Capture.Dispose();
        _taps.Remove(pid);
    }

    public void Dispose()
    {
        foreach (var pid in _taps.Keys.ToList()) Drop(pid);
    }
}
