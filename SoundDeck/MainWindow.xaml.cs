using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundDeck.Audio;

namespace SoundDeck;

public partial class MainWindow : Window
{
    private static readonly string[] Extensions = [".wav", ".mp3", ".m4a", ".aac", ".wma", ".flac", ".aiff"];
    private readonly Settings _settings = Settings.Load(Settings.DefaultPath);
    private readonly MixerEngine _engine;
    private readonly ObservableCollection<ClipTile> _clips = [];
    private readonly ObservableCollection<AppRow> _apps = [];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly bool _ready;
    private bool _updating;

    public MainWindow()
    {
        InitializeComponent();
        MicVolume.Value = _settings.MicVolume;
        MicMute.IsChecked = _settings.MicMuted;
        MonitorVolume.Value = _settings.MonitorVolume;
        MonitorOn.IsChecked = _settings.MonitorOn;

        _engine = new MixerEngine(_settings.MicId, _settings.HeadsetId);
        _ready = true;
        ApplyMix();
        _engine.StateChanged += s => Dispatcher.BeginInvoke(() => Show(s));

        ClipList.ItemsSource = _clips;
        AppList.ItemsSource = _apps;
        foreach (var c in _settings.Clips.ToList()) AddTile(c);
        RefreshEmpty();

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Save(); };
        var meters = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        meters.Tick += (_, _) =>
        {
            MicMeter.Value = Meter(MicMeter.Value, _engine.TakeMicPeak());
            CableMeter.Value = Meter(CableMeter.Value, _engine.TakeCablePeak());
        };
        meters.Start();
    }

    /// <summary>Maps -60..0 dB to 0..1 and falls back gradually.</summary>
    private static double Meter(double shown, float peak) =>
        Math.Max(shown - 0.05, Math.Clamp(1 + 20 * Math.Log10(Math.Max(peak, 1e-6)) / 60, 0, 1));

    private void Show(EngineState s)
    {
        _updating = true;
        Fill(MicBox, s.Mics, s.MicId);
        Fill(HeadBox, s.Outputs, s.HeadsetId);
        _updating = false;
        if (_settings.MicId != s.MicId || _settings.HeadsetId != s.HeadsetId)
        {
            (_settings.MicId, _settings.HeadsetId) = (s.MicId, s.HeadsetId);
            SaveSoon();
        }

        CablePanel.Visibility = s.CableFound ? Visibility.Collapsed : Visibility.Visible;
        var problem = s.Problem
            ?? (MicBox.SelectedItem == null ? "Your microphone is disconnected. SoundDeck will pick it up again when it's back."
            : HeadBox.SelectedItem == null ? "Your headset is disconnected. SoundDeck will pick it up again when it's back." : null);
        ProblemText.Text = problem ?? "";
        ProblemPanel.Visibility = problem == null ? Visibility.Collapsed : Visibility.Visible;

        foreach (var gone in _apps.Where(r => s.Apps.All(a => a.Pid != r.Pid)).ToList()) _apps.Remove(gone);
        foreach (var a in s.Apps)
        {
            var row = _apps.FirstOrDefault(r => r.Pid == a.Pid);
            if (row == null) _apps.Add(row = new AppRow(a.Pid, _engine.SetAppVolume));
            row.Update(a);
        }
        RefreshEmpty();
    }

    private static void Fill(ComboBox box, List<DeviceInfo> devices, string? id)
    {
        if (box.IsDropDownOpen) return;
        if (box.ItemsSource is not List<DeviceInfo> old || !old.SequenceEqual(devices)) box.ItemsSource = devices;
        box.SelectedItem = devices.FirstOrDefault(d => d.Id == id);
    }

    private void RefreshEmpty()
    {
        NoClips.Visibility = _clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoApps.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MicBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (!_updating && MicBox.SelectedItem is DeviceInfo d) _engine.SelectMic(d.Id);
    }

    private void HeadBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (!_updating && HeadBox.SelectedItem is DeviceInfo d) _engine.SelectHeadset(d.Id);
    }

    private void Mix_Changed(object s, RoutedEventArgs e) { if (_ready) { ApplyMix(); SaveSoon(); } }

    private void ApplyMix()
    {
        _engine.MicVolume = (float)(_settings.MicVolume = MicVolume.Value);
        _engine.MicMuted = _settings.MicMuted = MicMute.IsChecked == true;
        _engine.MonitorVolume = (float)(_settings.MonitorVolume = MonitorVolume.Value);
        _engine.MonitorOn = _settings.MonitorOn = MonitorOn.IsChecked == true;
    }

    // Sounds

    private void AddClips_Click(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Filter = "Audio files|*" + string.Join(";*", Extensions) };
        if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
    }

    private void Window_DragOver(object s, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            AddFiles(files.Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())));
    }

    private void AddFiles(IEnumerable<string> files)
    {
        foreach (var f in files) AddTile(new ClipSetting { Path = f, Name = Path.GetFileNameWithoutExtension(f) });
        RefreshEmpty();
        SaveSoon();
    }

    private async void AddTile(ClipSetting setting)
    {
        var tile = new ClipTile(setting);
        tile.PropertyChanged += (_, e) => { if (e.PropertyName is "Name" or "Volume") SaveSoon(); };
        _clips.Add(tile);
        try { tile.Clip = await Task.Run(() => Audio.Clip.Load(setting.Path)); }
        catch (Exception e)
        {
            tile.Status = e switch
            {
                FileNotFoundException or DirectoryNotFoundException => "File not found",
                InvalidOperationException => e.Message,
                _ => "Can't read this file",
            };
        }
    }

    private static ClipTile Tile(object sender) => (ClipTile)((FrameworkElement)sender).DataContext;

    private void Clip_Click(object s, RoutedEventArgs e) { if (Tile(s).Clip is { } clip) _engine.Play(clip); }
    private void StopAll_Click(object s, RoutedEventArgs e) => _engine.StopClips();
    private void Rename_Click(object s, RoutedEventArgs e) => Tile(s).Editing = true;
    private void Remove_Click(object s, RoutedEventArgs e) { _clips.Remove(Tile(s)); RefreshEmpty(); SaveSoon(); }

    private void More_Click(object s, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)s, DataContext = Tile(s) };
        var rename = new MenuItem { Header = "Rename" };
        var remove = new MenuItem { Header = "Remove" };
        rename.Click += Rename_Click;
        remove.Click += Remove_Click;
        menu.Items.Add(rename);
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private void Edit_Shown(object s, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { ((TextBox)s).Focus(); ((TextBox)s).SelectAll(); });
    }

    private void Edit_Done(object s, RoutedEventArgs e) { if (((TextBox)s).DataContext is ClipTile t) t.Editing = false; }

    private void Edit_KeyDown(object s, KeyEventArgs e)
    {
        var box = (TextBox)s;
        if (e.Key == Key.Escape) box.Text = Tile(s).Name;
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        Tile(s).Editing = false;
        e.Handled = true;
    }

    // Links, saving and closing

    private void GetCable_Click(object s, RoutedEventArgs e) => Open("https://vb-audio.com/Cable/");
    private void VolumeMixer_Click(object s, RoutedEventArgs e) => Open("ms-settings:apps-volume");
    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    private void Save()
    {
        _settings.Clips = _clips.Select(c => c.Setting).ToList();
        try { _settings.Save(Settings.DefaultPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ProblemText.Text = "Could not save your settings: " + e.Message;
            ProblemPanel.Visibility = Visibility.Visible;
        }
    }

    private void Window_Closing(object? s, System.ComponentModel.CancelEventArgs e) { Save(); _engine.Dispose(); }
}
