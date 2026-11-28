namespace MindStudio.Engine;

/// <summary>Plain stereo audio held in memory as 32-bit floats in the -1..1 range.</summary>
public sealed class StereoBuffer
{
    public float[] Left { get; }
    public float[] Right { get; }
    public int SampleRate { get; }
    public int Length => Left.Length;
    public double DurationSec => (double)Length / SampleRate;

    public StereoBuffer(float[] left, float[] right, int sampleRate)
    {
        if (left.Length != right.Length) throw new ArgumentException("Left and right channels must be the same length.");
        Left = left; Right = right; SampleRate = sampleRate;
    }

    public static StereoBuffer Silence(double seconds, int sampleRate)
    {
        int n = Math.Max(1, (int)Math.Round(seconds * sampleRate));
        return new StereoBuffer(new float[n], new float[n], sampleRate);
    }
}

public sealed class RenderResult
{
    public required StereoBuffer Audio { get; init; }
    /// <summary>Gain applied at the end to prevent clipping, in dB (0 when none was needed).</summary>
    public double ClipProtectionDb { get; init; }
}

/// <summary>
/// Brain Sound Studio-style processing: takes a piece of music and pulses it at a slowly changing
/// beat rate, optionally mixing in binaural, monaural or isochronic tones that follow the same rate.
///
/// Everything is driven by one phase accumulator: each sample, the phase advances by beatHz / sampleRate,
/// so when the beat rate glides (say 12 Hz down to 4 Hz) the pulses stay smooth with no jumps or clicks.
/// </summary>
public static class Renderer
{
    private const double TwoPi = Math.PI * 2.0;

    /// <summary>
    /// Pulse shape in the 0..1 range for a phase in cycles. sharpness 0 is a smooth sine;
    /// higher values squeeze it toward a square wave (a crisper, more "isochronic" pulse) without hard clicks.
    /// </summary>
    public static double Pulse(double phase, double sharpness)
    {
        double s = Math.Sin(TwoPi * phase);
        if (sharpness <= 0.001) return 0.5 + 0.5 * s;
        double k = 1.0 + sharpness * 15.0;
        return 0.5 + 0.5 * Math.Tanh(k * s) / Math.Tanh(k);
    }

    /// <summary>0..1 strength envelope: ramps up over EaseInSec and down over the final EaseOutSec.</summary>
    public static double Ease(double t, double total, double easeIn, double easeOut)
    {
        double a = easeIn > 0 ? Math.Min(1.0, t / easeIn) : 1.0;
        double b = easeOut > 0 ? Math.Min(1.0, (total - t) / easeOut) : 1.0;
        return Math.Clamp(Math.Min(a, b), 0.0, 1.0);
    }

    /// <summary>
    /// Renders a whole buffer in one go. Kept for tests and small jobs; the app now streams with
    /// <see cref="EntrainmentStream"/> instead, so long sessions never sit in memory.
    /// With PreventClipping on, the whole result is turned down if it would clip (the original behaviour).
    /// </summary>
    public static RenderResult Render(
        StereoBuffer source,
        BeatProgram program,
        EntrainmentSettings s,
        IProgress<double>? progress = null,
        CancellationToken cancel = default)
    {
        int n = source.Length;
        int sr = source.SampleRate;
        var outL = new float[n];
        var outR = new float[n];
        var stream = new EntrainmentStream(new BufferSource(source), program, s);

        int block = sr; // report progress once per second of audio
        var bl = new float[block];
        var br = new float[block];
        int done = 0;
        while (done < n)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report((double)done / n);
            int got = stream.Read(bl, br, Math.Min(block, n - done));
            if (got == 0) break;
            Array.Copy(bl, 0, outL, done, got);
            Array.Copy(br, 0, outR, done, got);
            done += got;
        }

        double protectDb = 0;
        if (s.PreventClipping)
        {
            float peak = 0f;
            for (int i = 0; i < n; i++)
            {
                peak = Math.Max(peak, Math.Abs(outL[i]));
                peak = Math.Max(peak, Math.Abs(outR[i]));
            }
            const float ceiling = 0.97f; // about -0.3 dBFS, leaves room for MP3 encoding
            if (peak > ceiling)
            {
                float g = ceiling / peak;
                for (int i = 0; i < n; i++) { outL[i] *= g; outR[i] *= g; }
                protectDb = 20.0 * Math.Log10(g);
            }
        }

        progress?.Report(1.0);
        return new RenderResult { Audio = new StereoBuffer(outL, outR, sr), ClipProtectionDb = protectDb };
    }

    public static double DbToGain(double db) => Math.Pow(10.0, db / 20.0);

    /// <summary>
    /// Largest delay swing for pitch panning, in seconds. Because the swing is fixed, the pitch shift grows
    /// with the beat rate (as the MWS manual describes): at 10 Hz and 100% it is about ±1.3% (about 22 cents),
    /// at 50% about ±11 cents, and the two ears move in opposite directions.
    /// </summary>
    public const double PitchPanMaxSwingSec = 0.0002;

}

/// <summary>Standard RBJ-cookbook biquad filter (Direct Form I).</summary>
internal sealed class Biquad
{
    private readonly double _b0, _b1, _b2, _a1, _a2;
    private double _x1, _x2, _y1, _y2;

    private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
    }

    public static Biquad LowPass(double hz, int sr, double q = 0.70710678)
    {
        double w = 2 * Math.PI * hz / sr, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q);
        return new Biquad((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
    }

    public static Biquad HighPass(double hz, int sr, double q = 0.70710678)
    {
        double w = 2 * Math.PI * hz / sr, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q);
        return new Biquad((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
    }

    public double Process(double x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
        return y;
    }
}

/// <summary>Picks out one frequency band (high-pass then low-pass, 12 or 24 dB/octave edges).</summary>
internal sealed class BandSplitter
{
    private readonly Biquad[] _stages;
    private BandSplitter(Biquad[] stages) { _stages = stages; }

    public static BandSplitter Create(BandLimit band, int sr)
    {
        // Keep at least 10 Hz of band below the top limit, so low sample rates with a high band can't invert the range.
        double top = sr * 0.45;
        double lo = Math.Clamp(band.LowHz, 20, Math.Max(20, top - 10));
        double hi = Math.Clamp(band.HighHz, Math.Min(lo + 10, top), Math.Max(top, lo + 10));
        var stages = band.Steep
            ? new[] { Biquad.HighPass(lo, sr), Biquad.HighPass(lo, sr), Biquad.LowPass(hi, sr), Biquad.LowPass(hi, sr) }
            : new[] { Biquad.HighPass(lo, sr), Biquad.LowPass(hi, sr) };
        return new BandSplitter(stages);
    }

    public double Process(double x)
    {
        foreach (var st in _stages) x = st.Process(x);
        return x;
    }
}

/// <summary>A short delay line read at a fractional position with cubic (Hermite) interpolation.</summary>
internal sealed class FractionalDelay
{
    private readonly double[] _buf;
    private int _write;

    public FractionalDelay(int size) { _buf = new double[Math.Max(8, size)]; }

    public void Clear() { Array.Clear(_buf); _write = 0; }

    public double Process(double x, double delaySamples)
    {
        _buf[_write] = x;
        double readPos = _write - delaySamples;
        int n = _buf.Length;
        int i1 = (int)Math.Floor(readPos);
        double f = readPos - i1;
        double xm1 = _buf[Mod(i1 - 1, n)], x0 = _buf[Mod(i1, n)], x1 = _buf[Mod(i1 + 1, n)], x2 = _buf[Mod(i1 + 2, n)];
        _write = (_write + 1) % n;
        double c0 = x0, c1 = 0.5 * (x1 - xm1), c2 = xm1 - 2.5 * x0 + 2 * x1 - 0.5 * x2, c3 = 0.5 * (x2 - xm1) + 1.5 * (x0 - x1);
        return ((c3 * f + c2) * f + c1) * f + c0;
    }

    private static int Mod(int a, int n) { int m = a % n; return m < 0 ? m + n : m; }
}
