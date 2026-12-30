using System.IO;
using System.Text.Json;

namespace SoundDeck;

public sealed class ClipSetting
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public double Volume { get; set; } = 1;
}

public sealed class Settings
{
    public string? MicId { get; set; }
    public string? HeadsetId { get; set; }
    public double MicVolume { get; set; } = 1;
    public bool MicMuted { get; set; }
    public double MonitorVolume { get; set; } = 1;
    public bool MonitorOn { get; set; } = true;
    public List<ClipSetting> Clips { get; set; } = [];

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundDeck", "settings.json");

    public static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new Settings(); }
        catch (JsonException)
        {
            // Keep the damaged file so the sound list can be recovered by hand.
            File.Copy(path, path + ".bad", true);
            return new Settings();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, true);
    }
}
