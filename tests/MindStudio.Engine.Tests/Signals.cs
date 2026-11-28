namespace MindStudio.Engine.Tests;

/// <summary>Synthetic test audio and small helpers, so the tests need no files from anywhere.</summary>
internal static class Signals
{
    /// <summary>A chord over smoothed noise: busy enough to exercise every filter.</summary>
    public static StereoBuffer Music(int sr, double seconds, int seed = 1)
    {
        int n = (int)(seconds * sr);
        var rnd = new Random(seed);
        var l = new float[n];
        var r = new float[n];
        double pl = 0, pr = 0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sr;
            pl = 0.97 * pl + 0.03 * (rnd.NextDouble() * 2 - 1);
            pr = 0.97 * pr + 0.03 * (rnd.NextDouble() * 2 - 1);
            double chord = 0.15 * Math.Sin(2 * Math.PI * 220 * t) + 0.1 * Math.Sin(2 * Math.PI * 330 * t);
            l[i] = (float)(chord + 2.0 * pl);
            r[i] = (float)(0.9 * chord + 2.0 * pr);
        }
        return new StereoBuffer(l, r, sr);
    }

    /// <summary>A pure tone (same in both ears): any click stands out against it.</summary>
    public static StereoBuffer Tone(int sr, double seconds, double hz, float amp = 0.5f)
    {
        int n = (int)(seconds * sr);
        var l = new float[n];
        for (int i = 0; i < n; i++) l[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / sr));
        return new StereoBuffer(l, (float[])l.Clone(), sr);
    }

    public static EntrainmentSettings AllEffects()
    {
        var s = new EntrainmentSettings { PreventClipping = false, EaseInSec = 3, EaseOutSec = 2, MusicGainDb = -1 };
        s.VolumePulse = new MusicEffect { Enabled = true, Depth = 0.6, Sharpness = 0.3 };
        s.StereoPulse = new MusicEffect { Enabled = true, Depth = 0.3, Sharpness = 0.2 };
        s.FilterPulse = new MusicEffect { Enabled = true, Depth = 0.5, Sharpness = 0.1 };
        s.PitchPan = new MusicEffect { Enabled = true, Depth = 0.8, Sharpness = 0.0 };
        s.Band = new BandLimit { Enabled = true, LowHz = 200, HighHz = 700, Steep = true };
        s.Tones[0] = new ToneLayer { Enabled = true, Kind = ToneKind.Binaural, PitchHz = 180, VolumeDb = -24 };
        s.Tones[1] = new ToneLayer { Enabled = true, Kind = ToneKind.Isochronic, PitchHz = 300, VolumeDb = -28, Sharpness = 0.6 };
        return s;
    }

    public static BeatProgram Program() => new() { Nodes = { new(0, 13), new(4, 10), new(9, 6), new(14, 4) } };

    /// <summary>Reads a whole stream in blocks of the given size.</summary>
    public static StereoBuffer ReadAll(EntrainmentStream s, int block)
    {
        long n = s.LengthFrames;
        var l = new float[n];
        var r = new float[n];
        var bl = new float[block];
        var br = new float[block];
        long done = 0;
        while (done < n)
        {
            int got = s.Read(bl, br, (int)Math.Min(block, n - done));
            if (got == 0) break;
            Array.Copy(bl, 0, l, done, got);
            Array.Copy(br, 0, r, done, got);
            done += got;
        }
        return new StereoBuffer(l, r, s.SampleRate);
    }

    public static StereoBuffer ReadAll(IStereoSource s)
    {
        long n = s.LengthFrames;
        var l = new float[n];
        var r = new float[n];
        var bl = new float[4096];
        var br = new float[4096];
        long done = 0;
        while (true)
        {
            int got = s.Read(bl, br, 4096);
            if (got == 0) break;
            Array.Copy(bl, 0, l, done, got);
            Array.Copy(br, 0, r, done, got);
            done += got;
        }
        return new StereoBuffer(l, r, s.SampleRate);
    }

    public static double MaxDiff(float[] a, float[] b, int start = 0, int count = -1)
    {
        if (count < 0) count = Math.Min(a.Length, b.Length) - start;
        double d = 0;
        for (int i = start; i < start + count; i++) d = Math.Max(d, Math.Abs(a[i] - b[i]));
        return d;
    }
}
