using System.Text.Json;
using System.Text.Json.Serialization;

namespace MindStudio.Engine;

/// <summary>
/// Everything needed to recreate a render, saved as readable JSON (*.mindsession).
/// The music itself is referenced by path, not copied.
/// </summary>
public sealed class Session
{
    public int FormatVersion { get; set; } = 1;
    public string? MusicPath { get; set; }

    /// <summary>Used when there is no music (tones only).</summary>
    public double LengthSec { get; set; } = 600;

    public BeatProgram Program { get; set; } = Presets.All[0].ToProgram(600);
    public EntrainmentSettings Settings { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static Session FromJson(string json) =>
        JsonSerializer.Deserialize<Session>(json, Json) ?? throw new InvalidDataException("The session file is empty.");

    public void Save(string path) => File.WriteAllText(path, ToJson());
    public static Session Load(string path) => FromJson(File.ReadAllText(path));
}
