namespace MindStudio.Engine;

/// <summary>
/// The entrainment processing as a stream: pulls audio from a source a block at a time, keeps every filter,
/// delay line and oscillator running between blocks, and picks up new settings or a new beat program at the
/// start of the next block (no re-render). Seeking rebuilds the state with a short warm-up and works out the
/// beat position exactly, so the rhythm stays in step after a jump.
///
/// Live edits don't click: strengths, shapes and levels glide to their new values over about 20 ms, pitch
/// panning fades its delay line in and out instead of switching it, and a changed frequency band crossfades
/// from the old filters to the new ones. With settings that don't change, the output is exactly what the
/// original one-shot renderer produced.
///
/// Not thread-safe as a whole: one thread (the audio or export thread) calls Read/Seek. Other threads may call
/// <see cref="Update"/> and set <see cref="Bypass"/>; those are a single reference swap / flag.
/// </summary>
public sealed class EntrainmentStream
{
    private const double TwoPi = Math.PI * 2.0;

    /// <summary>Seconds of audio processed and thrown away after a seek, so filters settle before you hear them.</summary>
    public const double SeekWarmUpSec = 0.5;

    /// <summary>How quickly live changes glide to their new value (time constant), and how long band crossfades take.</summary>
    public const double SmoothingSec = 0.02;

    // Indices into the smoothed-value arrays. Tone layer k uses ToneBase + 2k (level) and ToneBase + 2k + 1 (shape).
    private const int MusicGain = 0, VolDepth = 1, VolSharp = 2, StDepth = 3, StSharp = 4, FiltMix = 5, FiltSharp = 6,
                      PpDepth = 7, PpSharp = 8, PpMix = 9, ToneBase = 10;

    private readonly IStereoSource _source;
    private readonly int _sr;
    private readonly double _totalSec;
    private readonly double _glide;          // one-pole coefficient for the ~20 ms glide
    private readonly int _crossfadeFrames;   // band-change crossfade length
    private volatile Config _cfg;
    private Config? _built;                  // the config the running state was last matched to

    // Running state.
    private long _pos;                       // frames processed (absolute position in the source)
    private double _beatPhase;               // cycles of the entrainment pulse
    private double _f1L, _f2L, _f1R, _f2R;   // filter-pulse low-pass state
    private bool _filterRunning;
    private BandSplitter? _bandL, _bandR;    // current band split (null = whole sound)
    private BandSplitter? _oldBandL, _oldBandR;
    private bool _oldBandWhole;              // the band we're fading from was "whole sound"
    private int _bandFadeLeft;               // frames of band crossfade still to go
    private string _bandKey = "";
    private readonly FractionalDelay _delayL, _delayR;
    private double[] _tonePhaseA = Array.Empty<double>(), _tonePhaseB = Array.Empty<double>();
    private double[] _cur = Array.Empty<double>(); // smoothed values as heard right now

    private float[] _inL = new float[4096], _inR = new float[4096];

    /// <summary>Plays the source untouched ("Hear original"). The effects keep their place, so switching back is seamless.</summary>
    public volatile bool Bypass;

    private long _endFrame = -1; // where the entrainment starts fading out early (-1 = only at the music's end)

    public EntrainmentStream(IStereoSource source, BeatProgram program, EntrainmentSettings settings)
    {
        _source = source;
        _sr = source.SampleRate;
        _totalSec = (double)source.LengthFrames / _sr;
        _glide = 1.0 - Math.Exp(-1.0 / (SmoothingSec * _sr));
        _crossfadeFrames = Math.Max(1, (int)(SmoothingSec * _sr));
        int delaySize = (int)Math.Ceiling(Renderer.PitchPanMaxSwingSec * _sr * 2) + 8;
        _delayL = new FractionalDelay(delaySize);
        _delayR = new FractionalDelay(delaySize);
        _cfg = new Config(program, settings, _sr);
        ResetState(0);
    }

    public int SampleRate => _sr;
    public long LengthFrames => _source.LengthFrames;
    public long Position => _pos;

    /// <summary>
    /// Ends the entrainment early: from <paramref name="frame"/> on, every pulse and tone fades out over the ease-out
    /// time (at once if that's 0), and the music plays on untouched. Used for live streams, which have no end of
    /// their own. An earlier end that's already set is kept. Safe to call from any thread.
    /// </summary>
    public void EndAt(long frame)
    {
        frame = Math.Max(0, frame);
        long cur = Interlocked.Read(ref _endFrame);
        while (cur < 0 || frame < cur)
        {
            long seen = Interlocked.CompareExchange(ref _endFrame, frame, cur);
            if (seen == cur) return;
            cur = seen;
        }
    }

    /// <summary>Where the early end starts, or -1 if none was set.</summary>
    public long EndFrame => Interlocked.Read(ref _endFrame);

    /// <summary>True once an early end has fully faded out: from here on only the music is heard.</summary>
    public bool FadedOut
    {
        get
        {
            long end = Interlocked.Read(ref _endFrame);
            return end >= 0 && _pos >= end + (long)Math.Ceiling(_cfg.S.EaseOutSec * _sr);
        }
    }

    /// <summary>Use new settings and/or a new beat program from the next block on. Safe to call from any thread.</summary>
    public void Update(BeatProgram program, EntrainmentSettings settings) => _cfg = new Config(program, settings, _sr);

    /// <summary>Jumps to <paramref name="frame"/>. Must be called on the thread that reads.</summary>
    public void Seek(long frame)
    {
        frame = Math.Clamp(frame, 0, _source.LengthFrames);
        long start = Math.Max(0, frame - (long)(SeekWarmUpSec * _sr));
        _source.Position = start;
        ResetState(start);
        // Run the warm-up through the effects and throw it away.
        var junkL = new float[4096];
        var junkR = new float[4096];
        while (_pos < frame)
        {
            int n = Read(junkL, junkR, (int)Math.Min(junkL.Length, frame - _pos));
            if (n == 0) break;
        }
    }

    /// <summary>Starts fresh at <paramref name="frame"/>, as if the session had played from the beginning with the current settings.</summary>
    private void ResetState(long frame)
    {
        _pos = frame;
        var cfg = _cfg;
        double t = (double)frame / _sr;
        double cycles = cfg.Program.CyclesUntil(t);
        // The pulse starts at its top (MWS's default 90 degrees), where binaural and monaural beats begin.
        _beatPhase = Wrap(0.25 + cycles);
        _f1L = _f2L = _f1R = _f2R = 0;
        _filterRunning = cfg.Target[FiltMix] > 0;
        _bandKey = cfg.BandKey;
        _bandL = cfg.UseBand ? BandSplitter.Create(cfg.S.Band, _sr) : null;
        _bandR = cfg.UseBand ? BandSplitter.Create(cfg.S.Band, _sr) : null;
        _oldBandL = _oldBandR = null;
        _bandFadeLeft = 0;
        _delayL.Clear(); _delayR.Clear();
        _cur = (double[])cfg.Target.Clone(); // no glide at a fresh start

        int nTones = cfg.Layers.Length;
        _tonePhaseA = new double[nTones];
        _tonePhaseB = new double[nTones];
        // Put each tone where it would be had it played from the start. The two binaural/monaural partials sit
        // half a beat-cycle either side of the carrier, so their difference (the beat) lines up with the pulse.
        for (int k = 0; k < nTones; k++)
        {
            double carrier = cfg.Layers[k].PitchHz * t;
            bool twoPartials = cfg.Layers[k].Kind != ToneKind.Isochronic;
            _tonePhaseA[k] = Wrap(twoPartials ? carrier - cycles * 0.5 : carrier);
            _tonePhaseB[k] = Wrap(twoPartials ? carrier + cycles * 0.5 : 0);
        }
        _built = cfg;
    }

    /// <summary>Processes up to <paramref name="count"/> frames into the two arrays. Returns 0 at the end.</summary>
    public int Read(float[] outL, float[] outR, int count)
    {
        if (_inL.Length < count) { _inL = new float[count]; _inR = new float[count]; }
        int n = _source.Read(_inL, _inR, count);
        if (n <= 0) return 0;

        var cfg = _cfg; // one snapshot per block
        if (!ReferenceEquals(cfg, _built)) Adopt(cfg);
        var s = cfg.S;
        var target = cfg.Target;
        var cur = _cur;
        int nValues = cur.Length;
        bool bypass = Bypass;
        long endFrame = Interlocked.Read(ref _endFrame);
        double endSec = endFrame >= 0 ? (double)endFrame / _sr : double.PositiveInfinity;

        for (int i = 0; i < n; i++)
        {
            // Glide every live value toward its setting; once there it stays exactly equal.
            for (int v = 0; v < nValues; v++)
            {
                double d = target[v] - cur[v];
                if (d != 0) cur[v] = Math.Abs(d) < 1e-7 ? target[v] : cur[v] + _glide * d;
            }

            double t = (double)(_pos + i) / _sr;
            double beatHz = Math.Clamp(cfg.Program.HzAt(t), BeatProgram.MinHz, BeatProgram.MaxHz);
            double ease = Renderer.Ease(t, _totalSec, s.EaseInSec, s.EaseOutSec);
            if (t >= endSec) ease = Math.Min(ease, s.EaseOutSec > 0 ? Math.Max(0.0, 1.0 - (t - endSec) / s.EaseOutSec) : 0.0);

            double l = _inL[i] * cur[MusicGain];
            double r = _inR[i] * cur[MusicGain];

            // 1. Filter pulse: cutoff sweeps between low and high on a log scale, so it sounds even.
            if (target[FiltMix] > 0 || cur[FiltMix] > 0)
            {
                if (!_filterRunning) { _f1L = _f2L = l; _f1R = _f2R = r; _filterRunning = true; } // start without a thump
                double p = Renderer.Pulse(_beatPhase, cur[FiltSharp]);
                double cutoff = Math.Exp(cfg.LogLow + (cfg.LogHigh - cfg.LogLow) * p);
                double a = 1.0 - Math.Exp(-TwoPi * cutoff / _sr);
                _f1L += a * (l - _f1L); _f2L += a * (_f1L - _f2L);
                _f1R += a * (r - _f1R); _f2R += a * (_f1R - _f2R);
                double mix = cur[FiltMix] * ease;
                l = l * (1.0 - mix) + _f2L * mix;
                r = r * (1.0 - mix) + _f2R * mix;
            }
            else _filterRunning = false;

            // 2 and 3. Volume pulse and left-right pulse, combined into one gain per ear.
            double gl = 1.0, gr = 1.0;
            if (target[VolDepth] != 0 || cur[VolDepth] != 0)
            {
                double p = Renderer.Pulse(_beatPhase, cur[VolSharp]);
                double g = 1.0 - cur[VolDepth] * ease * (1.0 - p);
                gl *= g; gr *= g;
            }
            if (target[StDepth] != 0 || cur[StDepth] != 0)
            {
                double d = cur[StDepth] * ease;
                gl *= 1.0 - d * (1.0 - Renderer.Pulse(_beatPhase, cur[StSharp]));
                gr *= 1.0 - d * (1.0 - Renderer.Pulse(_beatPhase + 0.5, cur[StSharp]));
            }
            // Pulse only the chosen band: (x - band) + g * band = x + (g - 1) * band. Without a band, the whole sound.
            double nl = _bandL != null ? l + (gl - 1.0) * _bandL.Process(l) : l * gl;
            double nr = _bandR != null ? r + (gr - 1.0) * _bandR.Process(r) : r * gr;
            if (_bandFadeLeft > 0)
            {
                // The band just changed: fade from the old split to the new one so the filters don't click.
                double ol = _oldBandWhole ? l * gl : l + (gl - 1.0) * _oldBandL!.Process(l);
                double or = _oldBandWhole ? r * gr : r + (gr - 1.0) * _oldBandR!.Process(r);
                double w = 1.0 - (double)_bandFadeLeft / _crossfadeFrames;
                nl = ol + (nl - ol) * w;
                nr = or + (nr - or) * w;
                if (--_bandFadeLeft == 0) { _oldBandL = _oldBandR = null; }
            }
            l = nl; r = nr;

            // 3b. Pitch panning: each ear's delay wobbles at the beat rate, in opposite directions. The delay lines
            //     always run, and switching the effect fades between the delayed and the direct sound.
            {
                double swing = cfg.MaxSwingSamples * cur[PpDepth] * ease;
                double w = 2.0 * Renderer.Pulse(_beatPhase, cur[PpSharp]) - 1.0;
                double centre = cfg.MaxSwingSamples + 2.0;
                double dl = _delayL.Process(l, centre + swing * w);
                double dr = _delayR.Process(r, centre - swing * w);
                double m = cur[PpMix];
                if (m >= 1.0) { l = dl; r = dr; }
                else if (m > 0.0) { l += (dl - l) * m; r += (dr - r) * m; }
            }

            // 4. Optional tones following the same beat rate.
            for (int k = 0; k < cfg.Layers.Length; k++)
            {
                int gi = ToneBase + 2 * k;
                if (cur[gi] == 0 && target[gi] == 0) continue; // switched off and fully faded
                var tone = cfg.Layers[k];
                double amp = cur[gi] * ease;
                double c = tone.PitchHz;
                switch (tone.Kind)
                {
                    case ToneKind.Binaural:
                    {
                        double sl = Math.Sin(TwoPi * _tonePhaseA[k]);
                        double sr2 = Math.Sin(TwoPi * _tonePhaseB[k]);
                        l += amp * sl; r += amp * sr2;
                        _tonePhaseA[k] = Wrap(_tonePhaseA[k] + (c - beatHz * 0.5) / _sr);
                        _tonePhaseB[k] = Wrap(_tonePhaseB[k] + (c + beatHz * 0.5) / _sr);
                        break;
                    }
                    case ToneKind.Monaural:
                    {
                        double v = 0.5 * (Math.Sin(TwoPi * _tonePhaseA[k]) + Math.Sin(TwoPi * _tonePhaseB[k]));
                        l += amp * v; r += amp * v;
                        _tonePhaseA[k] = Wrap(_tonePhaseA[k] + (c - beatHz * 0.5) / _sr);
                        _tonePhaseB[k] = Wrap(_tonePhaseB[k] + (c + beatHz * 0.5) / _sr);
                        break;
                    }
                    case ToneKind.Isochronic:
                    {
                        double v = Math.Sin(TwoPi * _tonePhaseA[k]) * Renderer.Pulse(_beatPhase, cur[gi + 1]);
                        l += amp * v; r += amp * v;
                        _tonePhaseA[k] = Wrap(_tonePhaseA[k] + c / _sr);
                        break;
                    }
                }
            }

            if (bypass) { outL[i] = _inL[i]; outR[i] = _inR[i]; }
            else { outL[i] = (float)l; outR[i] = (float)r; }
            _beatPhase = Wrap(_beatPhase + beatHz / _sr);
        }
        _pos += n;
        return n;
    }

    /// <summary>Adopts new settings on the reading thread, keeping everything that's running running.</summary>
    private void Adopt(Config cfg)
    {
        if (cfg.BandKey != _bandKey)
        {
            // Keep the old split for a short crossfade (unless one is already running; then just switch on from it).
            if (_bandFadeLeft == 0)
            {
                _oldBandWhole = _bandL == null;
                _oldBandL = _bandL; _oldBandR = _bandR;
                _bandFadeLeft = _crossfadeFrames;
            }
            _bandL = cfg.UseBand ? BandSplitter.Create(cfg.S.Band, _sr) : null;
            _bandR = cfg.UseBand ? BandSplitter.Create(cfg.S.Band, _sr) : null;
            _bandKey = cfg.BandKey;
        }

        if (cfg.Target.Length != _cur.Length)
        {
            // The number of tone layers changed: keep what can be kept.
            var cur = (double[])cfg.Target.Clone();
            Array.Copy(_cur, cur, Math.Min(_cur.Length, cur.Length));
            _cur = cur;
            Array.Resize(ref _tonePhaseA, cfg.Layers.Length);
            Array.Resize(ref _tonePhaseB, cfg.Layers.Length);
        }
        _built = cfg;
    }

    private static double Wrap(double phase) => phase - Math.Floor(phase);

    /// <summary>An immutable snapshot of everything the per-sample loop reads, precomputed once.</summary>
    private sealed class Config
    {
        public readonly BeatProgram Program;
        public readonly EntrainmentSettings S;
        public readonly double LogLow, LogHigh, MaxSwingSamples;
        public readonly ToneLayer[] Layers;   // every tone layer, on or off (off ones have target level 0)
        public readonly double[] Target;      // what each smoothed value should glide to
        public readonly bool UseBand;
        public readonly string BandKey;

        public Config(BeatProgram program, EntrainmentSettings settings, int sr)
        {
            Program = program.Clone();
            Program.Sort();
            S = settings.Clone();
            LogLow = Math.Log(Math.Max(20.0, S.FilterLowHz));
            LogHigh = Math.Log(Math.Max(S.FilterLowHz + 1.0, Math.Min(S.FilterHighHz, sr * 0.45)));
            MaxSwingSamples = Renderer.PitchPanMaxSwingSec * sr;
            Layers = S.Tones.ToArray();
            // The band split runs whenever the band is on: with no pulse active it passes the sound through exactly.
            UseBand = S.Band.Enabled;
            BandKey = UseBand ? $"{S.Band.LowHz}|{S.Band.HighHz}|{S.Band.Steep}" : "whole";

            Target = new double[ToneBase + 2 * Layers.Length];
            Target[MusicGain] = Renderer.DbToGain(S.MusicGainDb);
            Target[VolDepth] = S.VolumePulse.Enabled ? S.VolumePulse.Depth : 0;
            Target[VolSharp] = S.VolumePulse.Sharpness;
            Target[StDepth] = S.StereoPulse.Enabled ? S.StereoPulse.Depth : 0;
            Target[StSharp] = S.StereoPulse.Sharpness;
            Target[FiltMix] = S.FilterPulse.Enabled ? S.FilterPulse.Depth : 0;
            Target[FiltSharp] = S.FilterPulse.Sharpness;
            Target[PpDepth] = S.PitchPan.Depth;
            Target[PpSharp] = S.PitchPan.Sharpness;
            Target[PpMix] = S.PitchPan.Enabled && S.PitchPan.Depth > 0 ? 1 : 0;
            for (int k = 0; k < Layers.Length; k++)
            {
                Target[ToneBase + 2 * k] = Layers[k].Enabled ? Renderer.DbToGain(Layers[k].VolumeDb) : 0;
                Target[ToneBase + 2 * k + 1] = Layers[k].Sharpness;
            }
        }
    }
}
