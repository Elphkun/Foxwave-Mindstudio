using MindStudio.Engine.Tests.Reference;
using Xunit;

namespace MindStudio.Engine.Tests;

/// <summary>The streaming engine must sound exactly like the original renderer, however it is read.</summary>
public class StreamTests
{
    private const int Sr = 44100;

    public static IEnumerable<object[]> SettingsCases()
    {
        yield return new object[] { "all effects and two tones", Signals.AllEffects() };
        yield return new object[] { "defaults", new EntrainmentSettings { PreventClipping = false } };
        var quiet = new EntrainmentSettings { PreventClipping = false };
        quiet.VolumePulse.Enabled = false;
        quiet.Tones[1] = new ToneLayer { Enabled = true, Kind = ToneKind.Monaural, PitchHz = 250, VolumeDb = -20 };
        yield return new object[] { "band on, pulses off, second tone only", quiet };
    }

    [Theory]
    [MemberData(nameof(SettingsCases))]
    public void StreamMatchesOriginalRenderer(string name, EntrainmentSettings settings)
    {
        var music = Signals.Music(Sr, 16);
        var expected = Reference.Renderer.Render(new Reference.StereoBuffer(music.Left, music.Right, Sr), Signals.Program(), settings).Audio;
        var actual = Signals.ReadAll(new EntrainmentStream(new BufferSource(music), Signals.Program(), settings), 997);
        Assert.True(Signals.MaxDiff(actual.Left, expected.Left) == 0, $"{name}: left differs");
        Assert.True(Signals.MaxDiff(actual.Right, expected.Right) == 0, $"{name}: right differs");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(333)]
    [InlineData(4096)]
    [InlineData(44100)]
    public void BlockSizeDoesNotMatter(int block)
    {
        var music = Signals.Music(Sr, 6);
        var reference = Signals.ReadAll(new EntrainmentStream(new BufferSource(music), Signals.Program(), Signals.AllEffects()), 1000);
        var other = Signals.ReadAll(new EntrainmentStream(new BufferSource(music), Signals.Program(), Signals.AllEffects()), block);
        Assert.Equal(0, Signals.MaxDiff(reference.Left, other.Left));
        Assert.Equal(0, Signals.MaxDiff(reference.Right, other.Right));
    }

    [Fact]
    public void RendererWrapperMatchesOriginal()
    {
        var music = Signals.Music(Sr, 8);
        var s = Signals.AllEffects();
        s.PreventClipping = true;
        var expected = Reference.Renderer.Render(new Reference.StereoBuffer(music.Left, music.Right, Sr), Signals.Program(), s);
        var actual = Renderer.Render(music, Signals.Program(), s);
        Assert.Equal(expected.ClipProtectionDb, actual.ClipProtectionDb, 9);
        Assert.Equal(0, Signals.MaxDiff(expected.Audio.Left, actual.Audio.Left));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeekLandsInStep(bool tones)
    {
        var music = Signals.Music(Sr, 16);
        var s = Signals.AllEffects();
        s.Tones[0].Enabled = s.Tones[1].Enabled = tones;
        var continuous = Signals.ReadAll(new EntrainmentStream(new BufferSource(music), Signals.Program(), s), 4096);
        foreach (double at in new[] { 0.2, 6.3, 11.7 })
        {
            var stream = new EntrainmentStream(new BufferSource(music), Signals.Program(), s);
            long f = (long)(at * Sr);
            stream.Seek(f);
            Assert.Equal(f, stream.Position);
            int m = Sr;
            var l = new float[m];
            var r = new float[m];
            stream.Read(l, r, m);
            double d = 0;
            for (int i = 0; i < m; i++) d = Math.Max(d, Math.Max(Math.Abs(l[i] - continuous.Left[f + i]), Math.Abs(r[i] - continuous.Right[f + i])));
            Assert.True(d < 1e-3, $"seek to {at} s differs by {d}");
        }
    }

    [Fact]
    public void CyclesUntilMatchesPerSampleSum()
    {
        var p = new BeatProgram { Nodes = { new(0, 13), new(20, 10), new(60, 0.2), new(90, 45), new(110, 4) } }; // includes clamped stretches
        double sum = 0;
        int n = 120 * Sr;
        for (int i = 0; i < n; i++) sum += Math.Clamp(p.HzAt((double)i / Sr), BeatProgram.MinHz, BeatProgram.MaxHz) / Sr;
        Assert.Equal(sum, p.CyclesUntil(120), 2);
    }

    /// <summary>Live edits glide in: the biggest sample-to-sample step after an edit is no bigger than the tone's own.</summary>
    [Theory]
    [InlineData("volume")]
    [InlineData("pitchpan")]
    [InlineData("band")]
    [InlineData("bandoff")]
    [InlineData("gain")]
    public void LiveEditsDoNotClick(string edit)
    {
        var tone = Signals.Tone(Sr, 4, 440);
        var program = new BeatProgram { Nodes = { new(0, 10) } };
        var s = new EntrainmentSettings { PreventClipping = false, EaseInSec = 0, EaseOutSec = 0 };
        s.VolumePulse = new MusicEffect { Enabled = true, Depth = 0.2, Sharpness = 0.2 };
        s.Band = new BandLimit { Enabled = true, LowHz = 200, HighHz = 700 };
        var stream = new EntrainmentStream(new BufferSource(tone), program, s);
        int n = tone.Length, changeAt = 2 * Sr;
        var outL = new float[n];
        var bl = new float[1024];
        var br = new float[1024];
        int done = 0;
        bool changed = false;
        while (done < n)
        {
            if (!changed && done >= changeAt)
            {
                var s2 = s.Clone();
                switch (edit)
                {
                    case "volume": s2.VolumePulse.Depth = 0.9; break;
                    case "pitchpan": s2.PitchPan.Enabled = true; s2.PitchPan.Depth = 1.0; break;
                    case "band": s2.Band.LowHz = 300; s2.Band.HighHz = 1200; break;
                    case "bandoff": s2.Band.Enabled = false; break;
                    case "gain": s2.MusicGainDb = -12; break;
                }
                stream.Update(program, s2);
                changed = true;
            }
            int got = stream.Read(bl, br, Math.Min(1024, n - done));
            Array.Copy(bl, 0, outL, done, got);
            done += got;
        }
        double before = 0, after = 0;
        for (int i = 1; i < n; i++)
        {
            double step = Math.Abs(outL[i] - outL[i - 1]);
            if (i > Sr / 2 && i < changeAt - 1) before = Math.Max(before, step);
            if (i >= changeAt && i < changeAt + Sr / 10) after = Math.Max(after, step);
        }
        Assert.True(after <= before * 1.05, $"{edit}: step {after} after the edit vs {before} before");
    }

    [Fact]
    public void BypassPlaysTheOriginal()
    {
        var music = Signals.Music(Sr, 3);
        var stream = new EntrainmentStream(new BufferSource(music), Signals.Program(), Signals.AllEffects()) { Bypass = true };
        var heard = Signals.ReadAll(stream, 4096);
        Assert.Equal(0, Signals.MaxDiff(heard.Left, music.Left));
    }
}
