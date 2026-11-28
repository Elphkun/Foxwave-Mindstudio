using Xunit;

namespace MindStudio.Engine.Tests;

public class LimiterTests
{
    private const int Sr = 44100;

    [Fact]
    public void NeverGoesOverTheCeiling()
    {
        var hot = Signals.Music(Sr, 8);
        for (int i = 0; i < hot.Length; i++) { hot.Left[i] *= 3f; hot.Right[i] *= 3f; }
        var lim = new PeakLimiter(Sr, -1.0);
        for (int o = 0; o < hot.Length; o += 4096)
        {
            int c = Math.Min(4096, hot.Length - o);
            var l = hot.Left.AsSpan(o, c).ToArray();
            var r = hot.Right.AsSpan(o, c).ToArray();
            lim.Process(l, r, c);
            for (int i = 0; i < c; i++)
            {
                Assert.True(Math.Abs(l[i]) <= 0.8913 + 1e-4, $"left {l[i]} at {o + i}");
                Assert.True(Math.Abs(r[i]) <= 0.8913 + 1e-4, $"right {r[i]} at {o + i}");
            }
        }
        Assert.True(lim.MinGain < 0.9); // it did have to work
    }

    [Fact]
    public void LeavesQuietAudioUntouched()
    {
        var quiet = Signals.Music(Sr, 4);
        for (int i = 0; i < quiet.Length; i++) { quiet.Left[i] *= 0.3f; quiet.Right[i] *= 0.3f; }
        var l = (float[])quiet.Left.Clone();
        var r = (float[])quiet.Right.Clone();
        var lim = new PeakLimiter(Sr, -1.0);
        lim.Process(l, r, l.Length);
        int lat = lim.LatencyFrames;
        for (int i = lat; i < l.Length; i++) Assert.Equal(quiet.Left[i - lat], l[i]);
        Assert.Equal(0, lim.FramesLimited);
    }
}

public class PlaylistTests
{
    private const int Sr = 44100;

    [Fact]
    public void TimelineOverlapsByTheCrossfade()
    {
        var tl = new PlaylistTimeline(new long[] { 40L * Sr, 35L * Sr, 30L * Sr }, 3.0, Sr);
        Assert.Equal(new long[] { 0, 37L * Sr, 69L * Sr }, tl.Starts);
        Assert.Equal(new long[] { 0, 3L * Sr, 3L * Sr }, tl.Overlaps);
        Assert.Equal(99L * Sr, tl.TotalFrames);
        Assert.Equal(1, tl.SongAt(38L * Sr));
        Assert.Equal(2, tl.SongAt(98L * Sr));
    }

    [Fact]
    public void CrossfadeNeverExceedsHalfASong()
    {
        var tl = new PlaylistTimeline(new long[] { 4L * Sr, 2L * Sr }, 5.0, Sr);
        Assert.Equal(1L * Sr, tl.Overlaps[1]);
        Assert.Equal(5L * Sr, tl.TotalFrames);
    }

    [Fact]
    public void ZeroCrossfadeJoinsEndToEndWithAMicroFade()
    {
        var tl = new PlaylistTimeline(new long[] { 2L * Sr, 2L * Sr }, 0, Sr);
        Assert.Equal(4L * Sr, tl.TotalFrames);
        Assert.Equal((long)Math.Round(0.010 * Sr), tl.MicroFadeFrames);
    }

    [Fact]
    public void EqualPowerFadesKeepTheLoudnessEven()
    {
        var tl = new PlaylistTimeline(new long[] { 10L * Sr, 10L * Sr }, 2.0, Sr);
        long join = tl.Starts[1];
        for (long k = 0; k < tl.Overlaps[1]; k += 997)
        {
            double a = tl.Envelope(0, join - tl.Starts[0] + k), b = tl.Envelope(1, k);
            Assert.Equal(1.0, a * a + b * b, 4);
        }
    }

    private static (ChainedSource Source, StereoBuffer[] Songs) Chain(double crossfade)
    {
        var songs = new[] { Signals.Tone(Sr, 6, 220, 0.4f), Signals.Tone(Sr, 5, 330, 0.4f), Signals.Tone(Sr, 4, 262, 0.4f) };
        var tl = new PlaylistTimeline(songs.Select(s => (long)s.Length).ToArray(), crossfade, Sr);
        var open = songs.Select(s => (Func<IStereoSource>)(() => new BufferSource(s))).ToArray();
        return (new ChainedSource(tl, open, new double[songs.Length]) { PrefetchSec = 0 }, songs);
    }

    [Fact]
    public void JoinsAreAsSmoothAsTheSongs()
    {
        var (src, _) = Chain(1.0);
        var all = Signals.ReadAll(src);
        Assert.Equal(src.LengthFrames, all.Length);
        var tl = src.Timeline;
        double inside = 0, joins = 0;
        for (int i = 1; i < all.Length; i++)
        {
            double step = Math.Abs(all.Left[i] - all.Left[i - 1]);
            bool inJoin = Enumerable.Range(1, tl.Count - 1).Any(k => i >= tl.Starts[k] - 10 && i <= tl.Starts[k] + tl.Overlaps[k] + 10);
            if (inJoin) joins = Math.Max(joins, step); else inside = Math.Max(inside, step);
        }
        Assert.True(joins < inside * 1.6, $"join step {joins} vs inside {inside}");
    }

    [Fact]
    public void SeekIntoACrossfadeMatchesAContinuousRead()
    {
        var (src, _) = Chain(1.0);
        var all = Signals.ReadAll(src);
        foreach (double at in new[] { 5.3, 9.9, 2.0 })
        {
            var (s2, _) = Chain(1.0);
            long f = (long)(at * Sr);
            s2.Position = f;
            var l = new float[Sr / 2];
            var r = new float[Sr / 2];
            int got = s2.Read(l, r, l.Length);
            for (int i = 0; i < got; i++) Assert.True(Math.Abs(l[i] - all.Left[f + i]) < 1e-6, $"at {at} s + {i}");
        }
    }

    [Fact]
    public void ShortSourcesArePaddedWithSilence()
    {
        var song = Signals.Tone(Sr, 2, 220);
        var tl = new PlaylistTimeline(new long[] { 3L * Sr }, 0, Sr); // the timeline expects more than the song has
        var src = new ChainedSource(tl, new Func<IStereoSource>[] { () => new BufferSource(song) }, new double[1]) { PrefetchSec = 0 };
        var all = Signals.ReadAll(src);
        Assert.Equal(3L * Sr, all.Length);
        Assert.Equal(0f, all.Left[^1]);
    }

    [Fact]
    public void PerSongGainIsApplied()
    {
        var song = Signals.Tone(Sr, 1, 220);
        var tl = new PlaylistTimeline(new long[] { song.Length }, 0, Sr);
        var src = new ChainedSource(tl, new Func<IStereoSource>[] { () => new BufferSource(song) }, new[] { -6.0 }) { PrefetchSec = 0 };
        var all = Signals.ReadAll(src);
        double expected = Renderer.DbToGain(-6.0);
        Assert.Equal(song.Left[1000] * expected, all.Left[1000], 5);
    }

    [Fact]
    public void TrimmedSourcePlaysTheWindow()
    {
        var song = Signals.Tone(Sr, 3, 220);
        var t = new TrimmedSource(new BufferSource(song), Sr, Sr / 2);
        var all = Signals.ReadAll(t);
        Assert.Equal(Sr / 2, all.Length);
        Assert.Equal(song.Left[Sr + 10], all.Left[10]);
    }
}
