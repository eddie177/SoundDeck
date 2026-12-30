using System.ComponentModel;
using System.Runtime.CompilerServices;
using SoundDeck.Audio;

namespace SoundDeck;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class ClipTile(ClipSetting setting) : Observable
{
    private bool _editing;
    private string _status = "Loading…";
    private Clip? _clip;

    public ClipSetting Setting { get; } = setting;
    public Clip? Clip
    {
        get => _clip;
        set
        {
            _clip = value;
            if (value != null) { value.Volume = (float)Volume; Status = value.Length.ToString(@"m\:ss"); }
        }
    }
    public string Name { get => Setting.Name; set { if (!string.IsNullOrWhiteSpace(value)) Setting.Name = value.Trim(); Raise(); } }
    public double Volume
    {
        get => Setting.Volume;
        set { Setting.Volume = value; if (_clip != null) _clip.Volume = (float)value; Raise(); }
    }
    public string Status { get => _status; set { _status = value; Raise(); } }
    public bool Editing { get => _editing; set { _editing = value; Raise(); } }
}

public sealed class AppRow(uint pid, Action<uint, float> setVolume) : Observable
{
    private double _volume;
    private long _touched;
    public uint Pid { get; } = pid;
    public string Name { get; private set; } = "";
    public string? Error { get; private set; }
    public double Volume
    {
        get => _volume;
        set { _volume = value; _touched = Environment.TickCount64; setVolume(Pid, (float)value); Raise(); }
    }

    public void Update(RoutedApp a)
    {
        Name = a.Name;
        Error = a.Error == null ? null : "Can't be played in your headset: " + a.Error;
        // Leave the slider alone while it is being dragged.
        if (Environment.TickCount64 - _touched > 2000) { _volume = a.Volume; Raise(nameof(Volume)); }
        Raise(nameof(Name));
        Raise(nameof(Error));
    }
}
