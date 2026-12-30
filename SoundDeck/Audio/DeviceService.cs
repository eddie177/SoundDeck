using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundDeck.Audio;

public sealed record DeviceInfo(string Id, string Name, string Hardware)
{
    public override string ToString() => Name;
}

/// <summary>Lists devices and reports when they come and go. Use only from the audio thread.</summary>
public sealed class DeviceService : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _enum = new();
    public event Action? Changed;

    public DeviceService() => _enum.RegisterEndpointNotificationCallback(this);

    public List<DeviceInfo> List(DataFlow flow)
    {
        var list = new List<DeviceInfo>();
        foreach (var d in _enum.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            try { list.Add(new DeviceInfo(d.ID, d.FriendlyName, d.DeviceFriendlyName)); }
            catch (Exception) { /* vanished while being listed */ }
            finally { d.Dispose(); }
        }
        return list;
    }

    public MMDevice Open(string id) => _enum.GetDevice(id);

    public string? DefaultId(DataFlow flow)
    {
        if (!_enum.HasDefaultAudioEndpoint(flow, Role.Multimedia)) return null;
        using var d = _enum.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        return d.ID;
    }

    public static bool IsCable(DeviceInfo d) =>
        d.Hardware.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds the "CABLE Input" side, even if renamed. Newer drivers add a 16-channel twin, which is not it.</summary>
    public static DeviceInfo? FindCable(IEnumerable<DeviceInfo> outputs)
    {
        var cables = outputs.Where(IsCable).ToList();
        return cables.FirstOrDefault(d => d.Name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
            ?? cables.FirstOrDefault(d => !d.Name.Contains("16", StringComparison.Ordinal));
    }

    /// <summary>First-run choice: the HyperX if present, else the Windows default.</summary>
    public static string? Preferred(List<DeviceInfo> list, string? defaultId) =>
        (list.FirstOrDefault(d => d.Hardware.Contains("HyperX", StringComparison.OrdinalIgnoreCase))
         ?? list.FirstOrDefault(d => d.Id == defaultId)
         ?? list.FirstOrDefault())?.Id;

    public void Dispose()
    {
        _enum.UnregisterEndpointNotificationCallback(this);
        _enum.Dispose();
    }

    void IMMNotificationClient.OnDeviceStateChanged(string id, DeviceState state) => Changed?.Invoke();
    void IMMNotificationClient.OnDeviceAdded(string id) => Changed?.Invoke();
    void IMMNotificationClient.OnDeviceRemoved(string id) => Changed?.Invoke();
    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string id) { }
    void IMMNotificationClient.OnPropertyValueChanged(string id, PropertyKey key) { }
}
