using System.Text.Json;
using System.Text.Json.Serialization;

namespace MindStudio.Engine;

/// <summary>
/// Everything needed to recreate a render, saved as readable JSON (*.mindsession).
/// The music itself is referenced by path, not copied.
/// </summary>
public sealed class Session
{
    public int FormatVersion { get; set; } = 2;

    /// <summary>Old single-song sessions (format 1). Read on load into <see cref="Playlist"/>; never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MusicPath { get; set; }

    /// <summary>The music, in order. Empty means tones only.</summary>
    public Playlist Playlist { get; set; } = new();

    /// <summary>Used when there is no music (tones only).</summary>
    public double LengthSec { get; set; } = 600;

    /// <summary>
    /// Set when the session plays a live internet stream instead of the playlist. <see cref="LengthSec"/> is then the
    /// program's length. The stream's private key is never saved: the link keeps {key} in its place.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LiveStreamSource? Live { get; set; }

    public BeatProgram Program { get; set; } = Presets.All[0].ToProgram(600);
    public EntrainmentSettings Settings { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson()
    {
        if (Live != null) Live.Link = StreamLinks.SplitKey(Live.Link ?? "").Link; // a key must never reach the file
        return JsonSerializer.Serialize(this, Json);
    }

    public static Session FromJson(string json)
    {
        var s = JsonSerializer.Deserialize<Session>(json, Json) ?? throw new InvalidDataException("The session file is empty.");
        s.Playlist ??= new Playlist();
        s.Playlist.Entries ??= new List<PlaylistEntry>();
        // Format 1 kept one song in MusicPath: it becomes a playlist of one.
        if (s.Playlist.Entries.Count == 0 && !string.IsNullOrWhiteSpace(s.MusicPath))
            s.Playlist.Entries.Add(new PlaylistEntry { Path = s.MusicPath });
        s.MusicPath = null;
        s.FormatVersion = 2;
        return s;
    }

    /// <summary>Saves, recording each song's path relative to the session file as well.</summary>
    public void Save(string path)
    {
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? "";
        foreach (var e in Playlist.Entries)
            e.RelativePath = string.IsNullOrEmpty(e.Path) ? null : System.IO.Path.GetRelativePath(dir, e.Path);
        MusicPath = null;
        File.WriteAllText(path, ToJson());
    }

    /// <summary>Loads, and where a song isn't at its saved path, looks for it relative to the session file.</summary>
    public static Session Load(string path)
    {
        var s = FromJson(File.ReadAllText(path));
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? "";
        foreach (var e in s.Playlist.Entries)
        {
            if (File.Exists(e.Path) || string.IsNullOrEmpty(e.RelativePath)) continue;
            string candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, e.RelativePath));
            if (File.Exists(candidate)) e.Path = candidate;
        }
        return s;
    }
}

/// <summary>A live stream as a session's music: the station link (key taken out), its name, and how the program ends.</summary>
public sealed class LiveStreamSource
{
    public string Link { get; set; } = "";
    public string? Name { get; set; }

    /// <summary>"Hold", "FadeOut" or "Stop".</summary>
    public string EndAction { get; set; } = "Hold";
}
