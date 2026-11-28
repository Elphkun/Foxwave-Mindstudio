using Xunit;

namespace MindStudio.Engine.Tests;

public sealed class SessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "MindStudioTests-" + Guid.NewGuid().ToString("N"));

    public SessionTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void OldSingleSongSessionsOpenAsAPlaylistOfOne()
    {
        string song = Path.Combine(_dir, "song.wav");
        File.WriteAllText(song, "not really audio");
        string path = Path.Combine(_dir, "old.mindsession");
        File.WriteAllText(path, "{\"FormatVersion\":1,\"MusicPath\":" + System.Text.Json.JsonSerializer.Serialize(song) + ",\"LengthSec\":600}");

        var s = Session.Load(path);
        Assert.Single(s.Playlist.Entries);
        Assert.Equal(song, s.Playlist.Entries[0].Path);
        Assert.Equal(2, s.FormatVersion);
        Assert.Null(s.MusicPath);
    }

    [Fact]
    public void SongsAreFoundRelativeToTheSessionAfterAMove()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "a", "sessions"));
        string song = Path.Combine(_dir, "a", "song.wav");
        File.WriteAllText(song, "x");
        var s = new Session();
        s.Playlist.Entries.Add(new PlaylistEntry { Path = song, TrimStartSec = 1.5, GainDb = -3 });
        s.Playlist.CrossfadeSec = 4;
        string saved = Path.Combine(_dir, "a", "sessions", "mix.mindsession");
        s.Save(saved);
        Assert.DoesNotContain("MusicPath", File.ReadAllText(saved));
        Assert.Equal(Path.Combine("..", "song.wav"), s.Playlist.Entries[0].RelativePath);

        // Move the whole folder: the absolute path breaks, the relative one still works.
        string moved = Path.Combine(_dir, "b");
        Directory.Move(Path.Combine(_dir, "a"), moved);
        var back = Session.Load(Path.Combine(moved, "sessions", "mix.mindsession"));
        Assert.Equal(Path.Combine(moved, "song.wav"), back.Playlist.Entries[0].Path);
        Assert.Equal(1.5, back.Playlist.Entries[0].TrimStartSec);
        Assert.Equal(-3, back.Playlist.Entries[0].GainDb);
        Assert.Equal(4, back.Playlist.CrossfadeSec);
    }
}

public class MwsImportTests
{
    /// <summary>A tiny hand-written session in the Mind WorkStation format (no real MWS files are used).</summary>
    private const string Xml = """
        <session version="1.1.0.1">
          <properties><length>20</length><fadein>10</fadein><fadeout>30</fadeout>
            <description>{\rtf1\ansi \b\caps Description:\b0\caps0\par A test session.\par}</description>
          </properties>
          <engines />
          <controllers>
            <track><properties><id>Alpha</id><type>501</type></properties>
              <blocks><block><properties><type>501</type><start>00:00:00</start><duration>00:20:00</duration></properties>
                <nodes>
                  <node value="13" time="00:00:00" ramp="True" ramp_type="1" />
                  <node value="10" time="00:03:00" ramp="True" ramp_type="1" />
                </nodes></block></blocks></track>
          </controllers>
          <content>
            <track><properties><id>Tones Track 1</id><type>2</type>
                <ent_controllers><ent_controller_params><ent_control_type>0</ent_control_type>
                  <graph_control_params><track_control_params><track_id>Alpha</track_id></track_control_params></graph_control_params>
                </ent_controller_params></ent_controllers></properties>
              <blocks><block><properties><type>2</type><id>Binaural Beats 1</id><start>00:00:00</start><duration>00:20:00</duration>
                  <tonegen_properties><tonegen_type>2</tonegen_type></tonegen_properties></properties>
                <nodes><node value="180" time="00:00:00" /></nodes>
                <effects><effect><properties><type>10</type></properties><nodes><node value="10" time="00:00:00" /></nodes></effect></effects>
              </block></blocks></track>
            <track><properties><id>Sound Track 1</id><type>0</type>
                <ent_controllers><ent_controller_params><ent_control_type>0</ent_control_type>
                  <graph_control_params><track_control_params><track_id>Alpha</track_id></track_control_params></graph_control_params>
                </ent_controller_params></ent_controllers></properties>
              <blocks><block><properties><type>0</type><id>Sound 1</id><start>00:00:00</start><duration>00:20:00</duration>
                  <soundfile_parameters><filepath>Rain.npsnd</filepath></soundfile_parameters></properties>
                <effects>
                  <effect><properties><type>10</type></properties><nodes><node value="100" time="00:00:00" /></nodes></effect>
                  <effect><properties><type>23</type></properties><nodes><node value="40" time="00:00:00" /></nodes></effect>
                  <effect><properties><type>33</type></properties><nodes><node value="90" time="00:00:00" /></nodes></effect>
                  <effect><properties><type>401</type></properties><elements><element><bandpass_properties><bands>
                    <band high="500" low="200" ramp="False" /></bands></bandpass_properties></element></elements></effect>
                </effects>
              </block></blocks></track>
          </content>
        </session>
        """;

    [Fact]
    public void ImportsTheProgramTonesAndPulse()
    {
        var r = MwsImporter.Parse(Xml, "Test Session");
        var nodes = r.Session.Program.Nodes;
        Assert.Equal(20 * 60, r.OriginalLengthSec, 3);
        Assert.Equal(2, nodes.Count);
        Assert.Equal(13, nodes[0].Hz, 3);
        Assert.Equal(180, nodes[1].TimeSec, 3);
        Assert.Equal(10, nodes[1].Hz, 3);

        var tone = r.Session.Settings.Tones.First(t => t.Enabled);
        Assert.Equal(ToneKind.Binaural, tone.Kind);
        Assert.Equal(180, tone.PitchHz, 3);

        var s = r.Session.Settings;
        Assert.True(s.VolumePulse.Enabled);
        Assert.Equal(0.4, s.VolumePulse.Depth, 3);
        Assert.True(s.Band.Enabled);
        Assert.Equal(200, s.Band.LowHz, 3);
        Assert.Equal(500, s.Band.HighHz, 3);
    }

    [Fact]
    public void DescriptionLosesItsRtfAndKeepsSmallCaps()
    {
        var r = MwsImporter.Parse(Xml, "Test Session");
        Assert.StartsWith("DESCRIPTION:", r.Description);
        Assert.Contains("A test session.", r.Description);
        Assert.DoesNotContain("\\", r.Description);
    }

    [Fact]
    public void NotesMentionTheMissingSoundBed()
    {
        var r = MwsImporter.Parse(Xml, "Test Session");
        Assert.Contains(r.Notes, n => n.Contains("Rain", StringComparison.OrdinalIgnoreCase) || n.Contains("sound", StringComparison.OrdinalIgnoreCase));
    }
}
