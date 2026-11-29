using System.Text;
using Xunit;

namespace MindStudio.Engine.Tests;

/// <summary>Live streams: playlist links, song titles in the stream, and the buffer that never lets playback stop.
/// Every link and key here is made up.</summary>
public class LiveStreamTests
{
    private const int Sr = 44100;

    // ───────── links ─────────

    [Fact]
    public void PlsListsEveryServerInOrder()
    {
        const string pls = "[playlist]\r\nNumberOfEntries=3\r\nFile2=http://b.example:80/ch_hi?abc123\r\nTitle1=Test FM - Garage\r\n"
                         + "File1=http://a.example:80/ch_hi?abc123\r\nLength1=-1\r\nFile3=http://c.example:80/ch_hi?abc123\r\nVersion=2\r\n";
        Assert.Equal(new[] { "http://a.example:80/ch_hi?abc123", "http://b.example:80/ch_hi?abc123", "http://c.example:80/ch_hi?abc123" },
                     StreamLinks.ParsePlaylist(pls));
        Assert.Equal("Test FM - Garage", StreamLinks.PlaylistTitle(pls));
    }

    [Fact]
    public void M3uSkipsCommentsAndNonLinks()
    {
        const string m3u = "#EXTM3U\n#EXTINF:-1,Station\nhttp://a.example/stream\n\nnot a link\nhttps://b.example/stream\n";
        Assert.Equal(new[] { "http://a.example/stream", "https://b.example/stream" }, StreamLinks.ParsePlaylist(m3u));
    }

    [Theory]
    [InlineData("/premium_high/futuregarage.pls", true)]
    [InlineData("/list.M3U", true)]
    [InlineData("/futuregarage_hi", false)]
    [InlineData("/live.m3u8", false)]
    public void PlaylistLinksAreRecognised(string path, bool expected) => Assert.Equal(expected, StreamLinks.LooksLikePlaylist(path));

    [Theory]
    [InlineData("https://listen.example.fm/premium_high/ch.pls?listen_key=0123456789abcdef", "https://listen.example.fm/premium_high/ch.pls?listen_key=xxxx")]
    [InlineData("GET http://prem4.example.fm:80/ch_hi?0123456789abcdef failed", "GET http://prem4.example.fm:80/ch_hi?xxxx failed")]
    [InlineData("http://x.example/s?a=1&token=SECRET&b=2", "http://x.example/s?a=1&token=xxxx&b=2")]
    [InlineData("no links here", "no links here")]
    public void KeysAreRedacted(string input, string expected) => Assert.Equal(expected, StreamLinks.Redact(input));

    // ───────── song titles inside the stream ─────────

    /// <summary>Hands out at most a few bytes per read, like a slow network.</summary>
    private sealed class TrickleStream : MemoryStream
    {
        private readonly int _max;
        public TrickleStream(byte[] data, int max) : base(data) { _max = max; }
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, _max));
    }

    private static byte[] Meta(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        int blocks = (bytes.Length + 15) / 16;
        var block = new byte[1 + blocks * 16];
        block[0] = (byte)blocks;
        bytes.CopyTo(block, 1);
        return block;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public void TitleBlocksAreTakenOutOfTheAudio(int trickle)
    {
        const int metaInt = 16;
        var audio = Enumerable.Range(0, 64).Select(i => (byte)(i + 1)).ToArray();
        var wire = new List<byte>();
        for (int chunk = 0; chunk < 4; chunk++)
        {
            wire.AddRange(audio.Skip(chunk * metaInt).Take(metaInt));
            wire.AddRange(chunk switch
            {
                0 => Meta("StreamTitle='Artist One - Song';StreamUrl='';"),
                2 => Meta("StreamTitle='Artist Two - Café';"),
                _ => new byte[] { 0 }, // no news
            });
        }
        var titles = new List<string>();
        using var icy = new IcyStream(new TrickleStream(wire.ToArray(), trickle), metaInt);
        icy.TitleChanged += titles.Add;
        var got = new byte[100];
        int n = icy.Read(got, 0, got.Length);
        Assert.Equal(64, n); // a read is filled completely, up to the end
        Assert.Equal(audio, got.Take(n).ToArray());
        Assert.Equal(new[] { "Artist One - Song", "Artist Two - Café" }, titles);
        Assert.Equal(64, icy.Position);
    }

    [Fact]
    public void WithoutTitlesTheStreamPassesThrough()
    {
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        using var icy = new IcyStream(new TrickleStream(data, 13), 0);
        var got = new byte[1000];
        Assert.Equal(1000, icy.Read(got, 0, 1000));
        Assert.Equal(data, got);
    }

    [Theory]
    [InlineData("StreamTitle='A - B';", "A - B")]
    [InlineData("StreamTitle='It''s - Odd';StreamUrl='x';", "It''s - Odd")]
    [InlineData("StreamTitle='';", null)]
    [InlineData("StreamUrl='x';", null)]
    public void TitleParsing(string meta, string? expected) => Assert.Equal(expected, IcyStream.ParseTitle(meta));

    // ───────── the live buffer ─────────

    private static (float[] L, float[] R) Tone(int frames, float level = 0.5f)
    {
        var l = new float[frames];
        var r = new float[frames];
        for (int i = 0; i < frames; i++) l[i] = r[i] = level * (float)Math.Sin(2 * Math.PI * 440 * i / Sr);
        return (l, r);
    }

    private static float Peak(float[] x, int from, int to)
    {
        float p = 0;
        for (int i = from; i < to; i++) p = Math.Max(p, Math.Abs(x[i]));
        return p;
    }

    [Fact]
    public void SilenceUntilEnoughIsBufferedButNeverAnEnd()
    {
        var src = new LiveSource(Sr);
        var (l, r) = Tone(Sr); // one second: less than the start buffer
        src.Write(src.Generation, l, r, l.Length);
        var outL = new float[4096];
        var outR = new float[4096];
        Assert.Equal(4096, src.Read(outL, outR, 4096));
        Assert.Equal(0f, Peak(outL, 0, 4096));
        Assert.Equal(4096, src.Position);
    }

    [Fact]
    public void PlaysOnceBufferedThenFadesToSilenceWhenDry()
    {
        var src = new LiveSource(Sr);
        int frames = (int)(LiveSource.DefaultStartSec * Sr) + Sr; // four seconds
        var (l, r) = Tone(frames);
        src.Write(src.Generation, l, r, frames);

        var outL = new float[frames + Sr];
        var outR = new float[frames + Sr];
        Assert.Equal(outL.Length, src.Read(outL, outR, outL.Length));
        int fade = (int)(LiveSource.FadeSec * Sr);

        Assert.True(Peak(outL, fade, frames - fade) > 0.49f, "plays the music once buffered");
        Assert.True(Peak(outL, 0, 20) < 0.02f, "fades in");
        Assert.True(Math.Abs(outL[frames - 1]) < 1e-6, "fades out to nothing at the last buffered sample");
        Assert.True(Peak(outL, frames - fade / 4, frames) < 0.5f * 0.3f, "the last few ms are nearly faded out");
        Assert.Equal(0f, Peak(outL, frames, outL.Length)); // then silence, still counted as playing time
        Assert.Equal(1, src.Dropouts);
        Assert.False(src.IsPlayingAudio);
    }

    [Fact]
    public void ResumesAfterADropoutOnceASecondIsBuffered()
    {
        var src = new LiveSource(Sr);
        var (l, r) = Tone((int)(LiveSource.DefaultStartSec * Sr));
        src.Write(src.Generation, l, r, l.Length);
        var junkL = new float[l.Length + 100];
        var junkR = new float[l.Length + 100];
        src.Read(junkL, junkR, junkL.Length); // play it all and run dry

        var (l2, r2) = Tone((int)(0.5 * Sr));
        src.Write(src.Generation, l2, r2, l2.Length);
        var o = new float[1000];
        var o2 = new float[1000];
        src.Read(o, o2, 1000);
        Assert.Equal(0f, Peak(o, 0, 1000)); // half a second isn't enough yet

        src.Write(src.Generation, l2, r2, l2.Length); // now one second
        src.Read(o, o2, 1000);
        Assert.True(Peak(o, 0, 1000) > 0.4f);
    }

    [Fact]
    public void AFullBufferDropsTheOldestAudio()
    {
        var src = new LiveSource(Sr);
        int cap = (int)(LiveSource.CapacitySec * Sr);
        var (l, r) = Tone(cap);
        src.Write(src.Generation, l, r, cap);
        src.Write(src.Generation, l, r, Sr);
        Assert.Equal(Sr, src.DroppedFrames);
        Assert.Equal(LiveSource.CapacitySec, src.BufferedSec, 6);
    }

    [Fact]
    public void ClearIgnoresWritersFromBefore()
    {
        var src = new LiveSource(Sr);
        int oldGen = src.Generation;
        src.Clear();
        var (l, r) = Tone(4 * Sr);
        src.Write(oldGen, l, r, l.Length);
        Assert.Equal(0.0, src.BufferedSec);
        src.Write(src.Generation, l, r, l.Length);
        Assert.Equal(4.0, src.BufferedSec, 6);
    }

    [Fact]
    public void EntrainmentOnALiveStreamNeverEasesOutOrEnds()
    {
        var settings = Signals.AllEffects();
        settings.EaseInSec = 0;
        settings.EaseOutSec = 30;
        var program = new BeatProgram { Nodes = { new BeatNode(0, 10), new BeatNode(5, 6) } }; // holds 6 Hz after 5 s
        var src = new LiveSource(Sr);
        var stream = new EntrainmentStream(src, program, settings);

        var outL = new float[Sr];
        var outR = new float[Sr];
        for (int sec = 0; sec < 20; sec++)
        {
            // Silent "music", so what comes out is the tone layers alone, scaled by the ease.
            if (src.BufferedSec < 4) { var (l, r) = Tone(5 * Sr, 0f); src.Write(src.Generation, l, r, l.Length); }
            Assert.Equal(Sr, stream.Read(outL, outR, Sr));
        }
        // Twenty seconds in, long past the program's last point: the tones still play at full strength.
        float expected = (float)Renderer.DbToGain(settings.Tones.Where(t => t.Enabled).Max(t => t.VolumeDb));
        Assert.True(Peak(outL, 0, Sr) > expected * 0.9f);
        Assert.Equal(20L * Sr, stream.Position);
    }

    // ───────── ending a live program ─────────

    private static EntrainmentSettings NoPitchPan()
    {
        var s = Signals.AllEffects();
        s.PitchPan.Enabled = false; // pitch panning delays the sound slightly even at rest, so it's left out here
        s.EaseInSec = 0;
        s.EaseOutSec = 1;
        return s;
    }

    [Fact]
    public void EndAtFadesTheEntrainmentOutAndLeavesTheMusicUntouched()
    {
        var music = Signals.Music(Sr, 6);
        var settings = NoPitchPan();
        var normal = Signals.ReadAll(new EntrainmentStream(new BufferSource(music), Signals.Program(), settings), 1000);
        var ended = new EntrainmentStream(new BufferSource(music), Signals.Program(), settings);
        ended.EndAt(2 * Sr);
        Assert.False(ended.FadedOut);
        var got = Signals.ReadAll(ended, 1000);
        Assert.True(ended.FadedOut);

        // Up to the end point: exactly as without it.
        Assert.Equal(0.0, Signals.MaxDiff(got.Left, normal.Left, 0, 2 * Sr));
        // From a second later (the ease-out time) on: just the music at its set level.
        float gain = (float)Renderer.DbToGain(settings.MusicGainDb);
        double worst = 0;
        for (int i = 3 * Sr; i < music.Length; i++)
            worst = Math.Max(worst, Math.Max(Math.Abs(got.Left[i] - music.Left[i] * gain), Math.Abs(got.Right[i] - music.Right[i] * gain)));
        Assert.True(worst < 1e-6, $"music changed by {worst}");
        // In between it fades, so it differs from the stream that wasn't ended.
        Assert.True(Signals.MaxDiff(got.Left, normal.Left, 2 * Sr, Sr) > 0);
    }

    [Fact]
    public void EndAtWithNoEaseOutStopsAtOnceAndKeepsTheEarliestEnd()
    {
        var music = Signals.Music(Sr, 3);
        var settings = NoPitchPan();
        settings.EaseOutSec = 0;
        var s = new EntrainmentStream(new BufferSource(music), Signals.Program(), settings);
        s.EndAt(Sr);
        s.EndAt(2 * Sr); // a later end doesn't undo the earlier one
        Assert.Equal(Sr, s.EndFrame);
        var got = Signals.ReadAll(s, 4096);
        float gain = (float)Renderer.DbToGain(settings.MusicGainDb);
        for (int i = Sr; i < music.Length; i++) Assert.True(Math.Abs(music.Left[i] * gain - got.Left[i]) < 1e-6);
    }

    [Fact]
    public void HoldFromKeepsTheBeatInStepThenHoldsItsRate()
    {
        var p = Signals.Program(); // 13 Hz at 0, 10 at 4 s, 6 at 9 s, 4 at 14 s
        var held = p.HoldFrom(6.5);
        Assert.Equal(p.HzAt(6.5), held.HzAt(6.5), 9);
        Assert.Equal(p.HzAt(6.5), held.HzAt(100), 9);
        for (double t = 0; t <= 6.5; t += 0.25)
        {
            Assert.Equal(p.HzAt(t), held.HzAt(t), 9);
            Assert.Equal(p.CyclesUntil(t), held.CyclesUntil(t), 9);
        }
        Assert.Equal(4, p.Nodes.Count); // the original is left alone
    }

    // ───────── keys and drift ─────────

    [Theory]
    [InlineData("https://listen.example.fm/premium_high/ch.pls?listen_key=0123abcdef", "https://listen.example.fm/premium_high/ch.pls?listen_key={key}", "0123abcdef")]
    [InlineData("http://prem4.example.fm:80/ch_hi?0123abcdef99", "http://prem4.example.fm:80/ch_hi?{key}", "0123abcdef99")]
    [InlineData("http://x.example/s?a=1&token=T0K3N&b=2", "http://x.example/s?a=1&token={key}&b=2", "T0K3N")]
    [InlineData("https://listen.example.fm/ch.pls?listen_key={key}", "https://listen.example.fm/ch.pls?listen_key={key}", null)]
    [InlineData("http://ice.example.org:8000/stream.mp3", "http://ice.example.org:8000/stream.mp3", null)]
    public void KeysAreSplitOffAndPutBack(string input, string link, string? key)
    {
        var split = StreamLinks.SplitKey(input);
        Assert.Equal(link, split.Link);
        Assert.Equal(key, split.Key);
        if (key != null)
        {
            Assert.True(StreamLinks.NeedsKey(split.Link));
            Assert.Equal(input, StreamLinks.InsertKey(split.Link, key));
        }
    }

    /// <summary>Plays a live source for <paramref name="seconds"/>, with the "server" sending at
    /// <paramref name="sendRate"/> times the sound card's speed, in 0.1 s bursts.</summary>
    private static LiveSource RunWithDrift(double sendRate, double seconds, double startLevelSec)
    {
        var src = new LiveSource(Sr);
        var (l, r) = Tone(10 * Sr);
        int at = 0;
        void Send(int n) { while (n > 0) { int k = Math.Min(n, l.Length - at); src.Write(src.Generation, l[at..(at + k)], r[at..(at + k)], k); at = (at + k) % l.Length; n -= k; } }
        Send((int)(startLevelSec * Sr));
        var o = new float[Sr / 10];
        var o2 = new float[Sr / 10];
        double owed = 0;
        for (int block = 0; block < seconds * 10; block++)
        {
            owed += sendRate * Sr / 10;
            int n = (int)owed;
            owed -= n;
            Send(n);
            src.Read(o, o2, o.Length);
        }
        return src;
    }

    [Fact]
    public void AServerThatRunsFastIsSkippedBackTowardTheStartLevel()
    {
        var src = RunWithDrift(1.002, 1500, 3); // 0.2% fast (far more than real clocks): 3 s too much after 25 minutes
        Assert.True(src.Skips > 0);
        Assert.Equal(0, src.Repeats);
        Assert.Equal(0, src.Dropouts);
        Assert.True(src.BufferedSec < LiveSource.DefaultStartSec + LiveSource.DriftHighSec + 1);
    }

    [Fact]
    public void AServerThatRunsSlowIsStretchedInsteadOfDroppingOut()
    {
        var src = RunWithDrift(0.998, 1800, 3); // 0.2% slow: would run dry after 25 minutes
        Assert.True(src.Repeats > 0);
        Assert.Equal(0, src.Skips);
        Assert.Equal(0, src.Dropouts);
    }

    [Fact]
    public void ASteadyServerIsLeftAlone()
    {
        var src = RunWithDrift(1.0, 120, 3);
        Assert.Equal(0, src.Skips);
        Assert.Equal(0, src.Repeats);
        Assert.Equal(0, src.Dropouts);
    }

    [Fact]
    public void BufferSizeIsAdjustable()
    {
        var src = new LiveSource(Sr, 1.5);
        Assert.Equal(1.5, src.StartSec);
        var (l, r) = Tone((int)(1.6 * Sr));
        src.Write(src.Generation, l, r, l.Length);
        var o = new float[Sr / 10];
        var o2 = new float[Sr / 10];
        src.Read(o, o2, o.Length);
        Assert.True(src.IsPlayingAudio);
    }

    // ───────── AAC frames ─────────

    /// <summary>A fake ADTS frame: a real header (AAC-LC, no checksum) and a payload of <paramref name="fill"/>.</summary>
    private static byte[] AdtsFrame(int rateIndex, int channels, int payload, byte fill)
    {
        int len = 7 + payload;
        var f = new byte[len];
        f[0] = 0xFF;
        f[1] = 0xF1;                                                  // MPEG-4, layer 0, no checksum
        f[2] = (byte)((1 << 6) | (rateIndex << 2) | (channels >> 2)); // profile 1 = AAC-LC
        f[3] = (byte)(((channels & 3) << 6) | (len >> 11));
        f[4] = (byte)((len >> 3) & 0xFF);
        f[5] = (byte)(((len & 7) << 5) | 0x1F);
        f[6] = 0xFC;
        for (int i = 7; i < len; i++) f[i] = fill;
        return f;
    }

    [Fact]
    public void AdtsHeadersAreRead()
    {
        Assert.True(AdtsReader.TryParse(AdtsFrame(4, 2, 300, 0), out var h));
        Assert.Equal(44100, h.SampleRate);
        Assert.Equal(2, h.Channels);
        Assert.Equal(307, h.FrameLength);
        Assert.True(AdtsReader.TryParse(AdtsFrame(6, 1, 10, 0), out h));
        Assert.Equal(24000, h.SampleRate); // HE-AAC streams often say the half rate here
        Assert.False(AdtsReader.TryParse(new byte[] { 0xFF, 0xFB, 0x90, 0, 0, 0, 0 }, out _)); // an MP3 header, not AAC
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(100000)]
    public void AdtsFramesAreFoundEvenWhenJoiningMidFrame(int trickle)
    {
        var wire = new List<byte> { 0x12, 0x34, 0xFF, 0x00, 0x99 };     // the tail end of a frame we joined during
        var frames = new[] { AdtsFrame(3, 2, 200, 0xA1), AdtsFrame(3, 2, 50, 0xA2), AdtsFrame(3, 2, 1000, 0xA3) };
        foreach (var f in frames) wire.AddRange(f);
        var reader = new AdtsReader(new TrickleStream(wire.ToArray(), trickle));
        foreach (var expected in frames)
        {
            var got = reader.ReadFrame(out var h);
            Assert.Equal(expected, got);
            Assert.Equal(48000, h.SampleRate);
        }
        Assert.Null(reader.ReadFrame(out _));
    }

    // ───────── saving a live session ─────────

    [Fact]
    public void ALiveSessionSavesItsStationButNeverTheKey()
    {
        var session = new Session
        {
            LengthSec = 1800,
            Live = new LiveStreamSource { Link = "https://listen.example.fm/premium/ch.pls?listen_key=SECRET123", Name = "Example - Channel", EndAction = "FadeOut" },
        };
        string json = session.ToJson();
        Assert.DoesNotContain("SECRET123", json);
        var back = Session.FromJson(json);
        Assert.NotNull(back.Live);
        Assert.Equal("https://listen.example.fm/premium/ch.pls?listen_key={key}", back.Live!.Link);
        Assert.Equal("Example - Channel", back.Live.Name);
        Assert.Equal("FadeOut", back.Live.EndAction);
        Assert.Equal(1800, back.LengthSec);
    }

    [Fact]
    public void APlaylistSessionHasNoLivePart()
    {
        string json = new Session().ToJson();
        Assert.DoesNotContain("\"Live\"", json);
        Assert.Null(Session.FromJson(json).Live);
    }
}
