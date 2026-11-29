using System.Text.Json;

namespace MindStudio.App;

/// <summary>
/// Remembered between runs in %LOCALAPPDATA%\MindStudio\settings.json: window placement and the folders last
/// used for music, sessions and exports. A missing or damaged file just means starting with the defaults.
/// </summary>
internal sealed class AppSettings
{
    public int WindowX { get; set; }
    public int WindowY { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool Maximized { get; set; }
    public string? MusicFolder { get; set; }
    public string? SessionFolder { get; set; }
    public string? ExportFolder { get; set; }

    /// <summary>A stream's private listen key, encrypted for this Windows account (DPAPI, base64). Never the plain key.</summary>
    public string? ListenKeyProtected { get; set; }

    /// <summary>Seconds of a live stream to buffer before it plays.</summary>
    public double LiveBufferSec { get; set; } = MindStudio.Engine.LiveSource.DefaultStartSec;

    /// <summary>Stations played before, newest first. Links have the key taken out ({key}).</summary>
    public List<RecentStation> RecentStations { get; set; } = new();

    /// <summary>What a live stream does when its program runs out (a <see cref="LiveEndAction"/> name).</summary>
    public string? LiveEndAction { get; set; }

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindStudio", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception) { /* damaged or unreadable: use defaults */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception) { /* not worth bothering anyone about */ }
    }

    /// <summary>A folder for a file dialog, if it still exists.</summary>
    public static string? Existing(string? folder) => !string.IsNullOrEmpty(folder) && Directory.Exists(folder) ? folder : null;
}

/// <summary>A station played before: its name and its link with the key taken out.</summary>
internal sealed class RecentStation
{
    public string Name { get; set; } = "";
    public string Link { get; set; } = "";
    public override string ToString() => Name;
}
