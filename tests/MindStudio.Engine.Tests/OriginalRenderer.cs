// The original one-shot renderer, kept unchanged (namespace aside) as the reference the streaming engine must match.
// Test-only: the app never uses it.
using MindStudio.Engine;
namespace MindStudio.Engine.Tests.Reference;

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

    public static RenderResult Render(
        StereoBuffer source,
        BeatProgram program,
        EntrainmentSettings s,
        IProgress<double>? progress = null,
        CancellationToken cancel = default)
    {
        int sr = source.SampleRate;
        int n = source.Length;
        double total = source.DurationSec;
        var outL = new float[n];
        var outR = new float[n];

        var prog = program.Clone();
        prog.Sort();

        double musicGain = DbToGain(s.MusicGainDb);
        double logLow = Math.Log(Math.Max(20.0, s.FilterLowHz));
        double logHigh = Math.Log(Math.Max(s.FilterLowHz + 1.0, Math.Min(s.FilterHighHz, sr * 0.45)));

        var tones = s.Tones.Where(t => t.Enabled).ToArray();
        var toneGains = tones.Select(t => DbToGain(t.VolumeDb)).ToArray();
        var tonePhaseA = new double[tones.Length]; // left / lower partial, in cycles
        var tonePhaseB = new double[tones.Length]; // right / upper partial, in cycles

        // Start at the top of the pulse (Mind WorkStation's default phase of 90 degrees), which lines up
        // with where binaural and monaural beats begin.
        double beatPhase = 0.25;              // cycles of the entrainment pulse
        double f1L = 0, f2L = 0, f1R = 0, f2R = 0; // two-stage low-pass filter state per channel

        // Band-limited pulsing: split each channel into "the band" and "everything else" (x - band),
        // pulse only the band, then add them back. With the pulse at rest the sum is exactly the original.
        bool useBand = s.Band.Enabled && (s.VolumePulse.Enabled || s.StereoPulse.Enabled);
        var bandL = useBand ? BandSplitter.Create(s.Band, sr) : null;
        var bandR = useBand ? BandSplitter.Create(s.Band, sr) : null;

        // Pitch panning: each ear goes through a tiny delay line whose length wobbles at the beat rate,
        // in opposite directions per ear. A shrinking delay raises the pitch and a growing one lowers it.
        bool usePitchPan = s.PitchPan.Enabled && s.PitchPan.Depth > 0;
        double maxSwingSamples = PitchPanMaxSwingSec * sr;
        var delayL = usePitchPan ? new FractionalDelay((int)Math.Ceiling(maxSwingSamples * 2) + 8) : null;
        var delayR = usePitchPan ? new FractionalDelay((int)Math.Ceiling(maxSwingSamples * 2) + 8) : null;

        int block = sr; // report progress once per second of audio
        for (int i = 0; i < n; i++)
        {
            if (i % block == 0)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((double)i / n);
            }

            double t = (double)i / sr;
            double beatHz = Math.Clamp(prog.HzAt(t), BeatProgram.MinHz, BeatProgram.MaxHz);
            double ease = Ease(t, total, s.EaseInSec, s.EaseOutSec);

            double l = source.Left[i] * musicGain;
            double r = source.Right[i] * musicGain;

            // 1. Filter pulse: cutoff sweeps between low and high on a log scale, so it sounds even.
            if (s.FilterPulse.Enabled)
            {
                double p = Pulse(beatPhase, s.FilterPulse.Sharpness);
                double cutoff = Math.Exp(logLow + (logHigh - logLow) * p);
                double a = 1.0 - Math.Exp(-TwoPi * cutoff / sr);
                f1L += a * (l - f1L); f2L += a * (f1L - f2L);
                f1R += a * (r - f1R); f2R += a * (f1R - f2R);
                double mix = s.FilterPulse.Depth * ease;
                l = l * (1.0 - mix) + f2L * mix;
                r = r * (1.0 - mix) + f2R * mix;
            }

            // 2 and 3. Volume pulse and left-right pulse, combined into one gain per ear.
            //    Volume: loudness dips by up to Depth once per beat (amplitude modulation).
            //    Left-right: the same, but the ears are half a beat apart, so the sound alternates sides.
            double gl = 1.0, gr = 1.0;
            if (s.VolumePulse.Enabled)
            {
                double p = Pulse(beatPhase, s.VolumePulse.Sharpness);
                double g = 1.0 - s.VolumePulse.Depth * ease * (1.0 - p);
                gl *= g; gr *= g;
            }
            if (s.StereoPulse.Enabled)
            {
                double d = s.StereoPulse.Depth * ease;
                gl *= 1.0 - d * (1.0 - Pulse(beatPhase, s.StereoPulse.Sharpness));
                gr *= 1.0 - d * (1.0 - Pulse(beatPhase + 0.5, s.StereoPulse.Sharpness));
            }
            if (useBand)
            {
                double bl = bandL!.Process(l), br = bandR!.Process(r);
                l += (gl - 1.0) * bl;   // = (l - bl) + gl * bl
                r += (gr - 1.0) * br;
            }
            else
            {
                l *= gl; r *= gr;
            }

            // 3b. Pitch panning (applies to the whole sound, as in Mind WorkStation).
            if (usePitchPan)
            {
                double swing = maxSwingSamples * s.PitchPan.Depth * ease;
                double w = 2.0 * Pulse(beatPhase, s.PitchPan.Sharpness) - 1.0; // -1..1
                double centre = maxSwingSamples + 2.0;
                l = delayL!.Process(l, centre + swing * w);
                r = delayR!.Process(r, centre - swing * w);
            }

            // 4. Optional tones following the same beat rate.
            for (int k = 0; k < tones.Length; k++)
            {
                var tone = tones[k];
                double amp = toneGains[k] * ease;
                double c = tone.PitchHz;
                switch (tone.Kind)
                {
                    case ToneKind.Binaural:
                    {
                        // Left ear slightly low, right ear slightly high; the difference is the beat.
                        double sl = Math.Sin(TwoPi * tonePhaseA[k]);
                        double sr2 = Math.Sin(TwoPi * tonePhaseB[k]);
                        l += amp * sl; r += amp * sr2;
                        tonePhaseA[k] = Wrap(tonePhaseA[k] + (c - beatHz * 0.5) / sr);
                        tonePhaseB[k] = Wrap(tonePhaseB[k] + (c + beatHz * 0.5) / sr);
                        break;
                    }
                    case ToneKind.Monaural:
                    {
                        // The same two pitches, mixed before reaching the ears.
                        double v = 0.5 * (Math.Sin(TwoPi * tonePhaseA[k]) + Math.Sin(TwoPi * tonePhaseB[k]));
                        l += amp * v; r += amp * v;
                        tonePhaseA[k] = Wrap(tonePhaseA[k] + (c - beatHz * 0.5) / sr);
                        tonePhaseB[k] = Wrap(tonePhaseB[k] + (c + beatHz * 0.5) / sr);
                        break;
                    }
                    case ToneKind.Isochronic:
                    {
                        // One pitch, gated on and off by the beat pulse.
                        double v = Math.Sin(TwoPi * tonePhaseA[k]) * Pulse(beatPhase, tone.Sharpness);
                        l += amp * v; r += amp * v;
                        tonePhaseA[k] = Wrap(tonePhaseA[k] + c / sr);
                        break;
                    }
                }
            }

            outL[i] = (float)l;
            outR[i] = (float)r;
            beatPhase = Wrap(beatPhase + beatHz / sr);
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

    private static double Wrap(double phase) => phase - Math.Floor(phase);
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
        double lo = Math.Clamp(band.LowHz, 20, sr * 0.45);
        double hi = Math.Clamp(band.HighHz, lo + 10, sr * 0.45);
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
