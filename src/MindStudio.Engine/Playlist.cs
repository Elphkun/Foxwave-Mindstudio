namespace MindStudio.Engine;

/// <summary>One song in a playlist. Paths are kept both absolute and relative to the session file.</summary>
public sealed class PlaylistEntry
{
    public string Path { get; set; } = "";

    /// <summary>Relative to the session file's folder, written on save, so a moved folder still finds its music.</summary>
    public string? RelativePath { get; set; }

    /// <summary>Seconds skipped at the start of the song.</summary>
    public double TrimStartSec { get; set; }

    /// <summary>Seconds cut from the end of the song.</summary>
    public double TrimEndSec { get; set; }

    /// <summary>Level change for this song only, in dB.</summary>
    public double GainDb { get; set; }

    public PlaylistEntry Clone() => (PlaylistEntry)MemberwiseClone();
}

/// <summary>The songs to play one after another, joined with crossfades.</summary>
public sealed class Playlist
{
    public List<PlaylistEntry> Entries { get; set; } = new();

    /// <summary>Length of the overlap between songs. 0 joins them end to end with a tiny 10 ms fade.</summary>
    public double CrossfadeSec { get; set; } = 3.0;

    public Playlist Clone() => new() { Entries = Entries.Select(e => e.Clone()).ToList(), CrossfadeSec = CrossfadeSec };
}

/// <summary>
/// Where each song sits on the joined timeline. Each join overlaps the two songs by the crossfade (never more than
/// half of either song), so the total is the sum of the songs minus one crossfade per join.
/// </summary>
public sealed class PlaylistTimeline
{
    /// <summary>The tiny fade used when the crossfade is 0, so a butt join doesn't click.</summary>
    public const double MicroFadeSec = 0.010;

    public IReadOnlyList<long> Starts { get; }
    public IReadOnlyList<long> Lengths { get; }

    /// <summary>Overlap at the join before each song (index 0 is always 0).</summary>
    public IReadOnlyList<long> Overlaps { get; }

    /// <summary>Micro-fade length used at butt joins (0 when real crossfades are used).</summary>
    public long MicroFadeFrames { get; }

    public long TotalFrames { get; }
    public int SampleRate { get; }

    public PlaylistTimeline(IReadOnlyList<long> lengths, double crossfadeSec, int sampleRate)
    {
        SampleRate = sampleRate;
        Lengths = lengths.ToArray();
        long xf = (long)Math.Round(Math.Max(0, crossfadeSec) * sampleRate);
        MicroFadeFrames = xf == 0 ? (long)Math.Round(MicroFadeSec * sampleRate) : 0;
        var starts = new long[lengths.Count];
        var overlaps = new long[lengths.Count];
        long t = 0;
        for (int i = 0; i < lengths.Count; i++)
        {
            if (i > 0)
            {
                long o = Math.Min(xf, Math.Min(lengths[i - 1] / 2, lengths[i] / 2));
                overlaps[i] = o;
                t -= o;
            }
            starts[i] = t;
            t += lengths[i];
        }
        Starts = starts;
        Overlaps = overlaps;
        TotalFrames = Math.Max(0, t);
    }

    public int Count => Lengths.Count;

    /// <summary>The song playing at <paramref name="frame"/> (the later one inside a crossfade), or -1 if none.</summary>
    public int SongAt(long frame)
    {
        for (int i = Count - 1; i >= 0; i--)
            if (frame >= Starts[i]) return frame < Starts[i] + Lengths[i] || i == Count - 1 ? i : -1;
        return Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// Level for song <paramref name="i"/> at its own frame <paramref name="f"/>: equal-power fades in and out at the
    /// crossfades (sin/cos, so the loudness stays even), or a short linear fade at butt joins.
    /// </summary>
    public double Envelope(int i, long f)
    {
        double g = 1.0;
        long len = Lengths[i];
        if (i > 0)
        {
            long inLen = Overlaps[i] > 0 ? Overlaps[i] : MicroFadeFrames;
            if (inLen > 0 && f < inLen)
            {
                double u = (f + 0.5) / inLen;
                g *= Overlaps[i] > 0 ? Math.Sin(u * Math.PI / 2) : u;
            }
        }
        if (i < Count - 1)
        {
            long outLen = Overlaps[i + 1] > 0 ? Overlaps[i + 1] : MicroFadeFrames;
            long from = len - outLen;
            if (outLen > 0 && f >= from)
            {
                double u = (f - from + 0.5) / outLen;
                g *= Overlaps[i + 1] > 0 ? Math.Cos(u * Math.PI / 2) : 1.0 - u;
            }
        }
        return g;
    }
}

/// <summary>
/// Plays several sources (already at one sample rate) as one: each song is placed on a <see cref="PlaylistTimeline"/>,
/// faded in and out at the joins and summed where they overlap. Only the songs being heard are open, so memory
/// stays small however long the playlist is. A source that turns out shorter than expected is padded with silence.
/// </summary>
public sealed class ChainedSource : IStereoSource, IDisposable
{
    private readonly IReadOnlyList<Func<IStereoSource>> _open;
    private readonly double[] _gains;
    private readonly Dictionary<int, IStereoSource> _active = new();
    private readonly Dictionary<int, long> _activePos = new(); // where each open source will read next (song frames)
    private readonly Dictionary<int, Task<IStereoSource>> _prefetch = new(); // songs being opened ahead of time

    /// <summary>
    /// How far ahead the next song is opened on a worker thread, so slow decoders (an MP3 scans its whole file
    /// when it opens) never hold up the audio thread at a join. 0 opens songs only when they're first needed.
    /// </summary>
    public double PrefetchSec { get; set; } = 10.0;
    private float[] _tl = new float[4096], _tr = new float[4096], _rl = new float[4096], _rr = new float[4096];
    private long _pos;

    public PlaylistTimeline Timeline { get; }

    /// <param name="open">Opens song i at the timeline's sample rate.</param>
    /// <param name="gainsDb">Per-song level change in dB.</param>
    public ChainedSource(PlaylistTimeline timeline, IReadOnlyList<Func<IStereoSource>> open, IReadOnlyList<double> gainsDb)
    {
        Timeline = timeline;
        _open = open;
        _gains = gainsDb.Select(Renderer.DbToGain).ToArray();
    }

    public int SampleRate => Timeline.SampleRate;
    public long LengthFrames => Timeline.TotalFrames;

    public long Position
    {
        get => _pos;
        set => _pos = Math.Clamp(value, 0, LengthFrames); // open sources reposition themselves on the next read
    }

    public int Read(float[] left, float[] right, int count)
    {
        int n = (int)Math.Min(count, LengthFrames - _pos);
        if (n <= 0) return 0;
        Array.Clear(left, 0, n);
        Array.Clear(right, 0, n);

        var tl = Timeline;
        long a = _pos, b = _pos + n;
        for (int i = 0; i < tl.Count; i++)
        {
            long s0 = tl.Starts[i], s1 = s0 + tl.Lengths[i];
            long from = Math.Max(a, s0), to = Math.Min(b, s1);
            if (from >= to) { CloseIfDone(i, a); continue; }

            var src = Get(i);
            long songFrame = from - s0;
            if (_activePos[i] != songFrame) { src.Position = songFrame; _activePos[i] = songFrame; }

            int want = (int)(to - from);
            if (_tl.Length < want) { _tl = new float[want]; _tr = new float[want]; }
            int got = 0;
            while (got < want)
            {
                int chunk = want - got;
                if (_rl.Length < chunk) { _rl = new float[chunk]; _rr = new float[chunk]; }
                int r = src.Read(_rl, _rr, chunk);
                if (r <= 0) break;
                Array.Copy(_rl, 0, _tl, got, r);
                Array.Copy(_rr, 0, _tr, got, r);
                got += r;
            }
            _activePos[i] = songFrame + got;

            double gain = _gains[i];
            int off = (int)(from - a);
            for (int k = 0; k < got; k++)
            {
                double g = gain * tl.Envelope(i, songFrame + k);
                left[off + k] += (float)(_tl[k] * g);
                right[off + k] += (float)(_tr[k] * g);
            }
            // Anything the song didn't deliver stays silent.
        }
        _pos = b;
        Prefetch();
        return n;
    }

    /// <summary>Starts opening the next song in the background once playback is within PrefetchSec of it.</summary>
    private void Prefetch()
    {
        if (PrefetchSec <= 0) return;
        long ahead = (long)(PrefetchSec * SampleRate);
        for (int i = 0; i < Timeline.Count; i++)
        {
            long start = Timeline.Starts[i];
            if (start <= _pos || start - _pos > ahead) continue;
            if (_active.ContainsKey(i) || _prefetch.ContainsKey(i)) continue;
            var open = _open[i];
            _prefetch[i] = Task.Run(open);
        }
    }

    private IStereoSource Get(int i)
    {
        if (!_active.TryGetValue(i, out var src))
        {
            if (_prefetch.Remove(i, out var task)) src = task.GetAwaiter().GetResult(); // normally finished long ago
            else src = _open[i]();
            _active[i] = src;
            _activePos[i] = 0;
        }
        return src;
    }

    /// <summary>Closes a song once playback has moved past it (it reopens if you seek back).</summary>
    private void CloseIfDone(int i, long playPos)
    {
        if (!_active.TryGetValue(i, out var src)) return;
        long end = Timeline.Starts[i] + Timeline.Lengths[i];
        if (playPos >= end || playPos < Timeline.Starts[i] - Timeline.SampleRate * 5L)
        {
            (src as IDisposable)?.Dispose();
            _active.Remove(i);
            _activePos.Remove(i);
        }
    }

    public void Dispose()
    {
        foreach (var s in _active.Values) (s as IDisposable)?.Dispose();
        _active.Clear();
        _activePos.Clear();
        // Songs still opening in the background are closed as soon as they're ready.
        foreach (var t in _prefetch.Values)
            t.ContinueWith(done => { if (done.Status == TaskStatus.RanToCompletion) (done.Result as IDisposable)?.Dispose(); },
                           TaskScheduler.Default);
        _prefetch.Clear();
    }
}

/// <summary>A window of another source: skips <c>start</c> frames and plays <c>length</c> frames.</summary>
public sealed class TrimmedSource : IStereoSource, IDisposable
{
    private readonly IStereoSource _inner;
    private readonly long _start;
    private long _pos;

    public TrimmedSource(IStereoSource inner, long start, long length)
    {
        _inner = inner;
        _start = Math.Clamp(start, 0, inner.LengthFrames);
        LengthFrames = Math.Clamp(length, 0, inner.LengthFrames - _start);
        _inner.Position = _start;
    }

    public int SampleRate => _inner.SampleRate;
    public long LengthFrames { get; }

    public long Position
    {
        get => _pos;
        set { _pos = Math.Clamp(value, 0, LengthFrames); _inner.Position = _start + _pos; }
    }

    public int Read(float[] left, float[] right, int count)
    {
        int n = (int)Math.Min(count, LengthFrames - _pos);
        if (n <= 0) return 0;
        int got = _inner.Read(left, right, n);
        _pos += got;
        return got;
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
