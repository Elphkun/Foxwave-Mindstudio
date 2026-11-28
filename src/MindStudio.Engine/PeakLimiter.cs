namespace MindStudio.Engine;

/// <summary>
/// A gentle look-ahead peak limiter. It sees each peak a few milliseconds before it plays, eases the level
/// down just enough to keep it under the ceiling, then lets the level recover slowly. This replaces "turn the
/// whole file down", which needed the entire render in memory to find the loudest moment first.
///
/// The output is the input delayed by <see cref="LatencyFrames"/>. Exports drop that many frames at the start
/// and feed the same number of silent frames at the end (see <see cref="Flush"/>), so timing is unchanged.
/// </summary>
public sealed class PeakLimiter
{
    private readonly double _ceiling;
    private readonly int _look;
    private readonly double _releaseCoef;

    private readonly float[] _delayL, _delayR;  // the audio, delayed by _look frames
    private readonly double[] _need;            // "needed gain" per frame, for the last _look + 1 frames
    private readonly long[] _queue;             // monotonic queue of frame numbers: sliding minimum of _need
    private int _qHead, _qCount;
    private readonly double[] _avgRing;         // the last _look values of the held gain, for a box average
    private double _avgSum;
    private double _held = 1.0;
    private long _frame;

    /// <summary>Lowest gain applied so far (1 = never engaged).</summary>
    public double MinGain { get; private set; } = 1.0;

    /// <summary>Frames played more than 0.5 dB quieter than they came in.</summary>
    public long FramesLimited { get; private set; }

    public int LatencyFrames => _look;

    public PeakLimiter(int sampleRate, double ceilingDb = -1.0, double lookAheadMs = 5.0, double releaseMs = 150.0)
    {
        _ceiling = Renderer.DbToGain(ceilingDb);
        _look = Math.Max(1, (int)Math.Round(sampleRate * lookAheadMs / 1000.0));
        _releaseCoef = Math.Exp(-1.0 / (sampleRate * releaseMs / 1000.0));
        _delayL = new float[_look];
        _delayR = new float[_look];
        _need = new double[_look + 1];
        _queue = new long[_look + 1];
        _avgRing = new double[_look];
        Array.Fill(_avgRing, 1.0);
        _avgSum = _look;
    }

    /// <summary>Limits a block in place.</summary>
    public void Process(float[] left, float[] right, int count)
    {
        int win = _look + 1;
        for (int i = 0; i < count; i++)
        {
            float xl = left[i], xr = right[i];
            double peak = Math.Max(Math.Abs(xl), Math.Abs(xr));
            double need = peak > _ceiling ? _ceiling / peak : 1.0;

            // Sliding minimum of the needed gain over frames [_frame - _look, _frame].
            _need[(int)(_frame % win)] = need;
            while (_qCount > 0 && _need[(int)(_queue[(_qHead + _qCount - 1) % win] % win)] >= need) _qCount--;
            _queue[(_qHead + _qCount) % win] = _frame;
            _qCount++;
            while (_queue[_qHead] < _frame - _look) { _qHead = (_qHead + 1) % win; _qCount--; }
            double windowMin = _need[(int)(_queue[_qHead] % win)];

            // Drop at once, recover slowly. Never above what the window needs.
            _held = windowMin < _held ? windowMin : _held * _releaseCoef + windowMin * (1.0 - _releaseCoef);

            // A box average over the look-ahead turns the drop into a smooth ramp. Every value averaged is at most
            // the gain the oldest frame in the delay needs, so the frame that comes out never exceeds the ceiling.
            int a = (int)(_frame % _look);
            _avgSum += _held - _avgRing[a];
            _avgRing[a] = _held;
            double g = Math.Min(1.0, _avgSum / _look);

            float yl = _delayL[a], yr = _delayR[a]; // written _look frames ago
            _delayL[a] = xl; _delayR[a] = xr;
            left[i] = (float)(yl * g);
            right[i] = (float)(yr * g);

            if (_frame >= _look)
            {
                if (g < MinGain) MinGain = g;
                if (g < 0.944) FramesLimited++; // more than 0.5 dB down
            }
            _frame++;
        }
    }

    /// <summary>Pushes out the last <see cref="LatencyFrames"/> frames still in the delay line.</summary>
    public void Flush(float[] left, float[] right)
    {
        Array.Clear(left, 0, _look);
        Array.Clear(right, 0, _look);
        Process(left, right, _look);
    }
}
