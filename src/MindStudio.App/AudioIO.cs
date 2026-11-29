using MindStudio.Engine;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MindStudio.App;

/// <summary>What the app needs to know about a music file without decoding it.</summary>
internal sealed record MusicInfo(string Path, double DurationSec, int SampleRate);

/// <summary>Opening music files as streams and writing finished sessions out. Nothing here holds a whole song in memory.</summary>
internal static class AudioIO
{
    public const string OpenFilter = "Audio files|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.wma;*.aif;*.aiff|All files|*.*";

    /// <summary>Reads a file's length and sample rate (fast: it doesn't decode the audio).</summary>
    public static MusicInfo Probe(string path)
    {
        using var src = new FileSource(path);
        return new MusicInfo(path, (double)src.LengthFrames / src.SampleRate, src.SampleRate);
    }

    /// <summary>
    /// Streams a whole session through the entrainment and the limiter into a 16-bit WAV or a 320 kbps MP3.
    /// Runs on the calling thread; cancelling stops early and deletes the half-written file.
    /// </summary>
    public static ExportResult Export(IStereoSource source, BeatProgram program, EntrainmentSettings settings,
                                      string path, bool mp3, IProgress<double>? progress, CancellationToken cancel)
    {
        var provider = new ExportProvider(source, program, settings, progress, cancel);
        try
        {
            // Windows' MP3 encoder only takes 44.1 or 48 kHz; anything else is resampled to 48 kHz on the way.
            ISampleProvider mp3Input = source.SampleRate is 44100 or 48000 ? provider : new WdlResamplingSampleProvider(provider, 48000);
            if (mp3) MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(mp3Input), path, 320000);
            else WaveFileWriter.CreateWaveFile16(path, provider);
        }
        catch when (provider.Cancelled)
        {
            // The encoder may complain about the early end; the cancel is what matters.
        }
        if (provider.Cancelled)
        {
            TryDelete(path);
            return new ExportResult(true, 1.0, 0, 0);
        }
        progress?.Report(1.0);
        return new ExportResult(false, provider.Limiter?.MinGain ?? 1.0, provider.Limiter?.FramesLimited ?? 0, provider.FramesWritten);
    }

    /// <summary>
    /// Builds the joined playlist for playback or export. Every song is resampled to the first song's rate,
    /// trimmed as set, and placed on the timeline with crossfades. Songs open only while they're being heard.
    /// </summary>
    public static ChainedSource OpenPlaylist(IReadOnlyList<Song> songs, double crossfadeSec)
    {
        var (timeline, openers, gains) = Layout(songs, crossfadeSec);
        return new ChainedSource(timeline, openers, gains);
    }

    /// <summary>The playlist's timeline (song starts and total length) without opening anything.</summary>
    public static PlaylistTimeline Timeline(IReadOnlyList<Song> songs, double crossfadeSec) => Layout(songs, crossfadeSec).Timeline;

    private static (PlaylistTimeline Timeline, List<Func<IStereoSource>> Openers, List<double> Gains) Layout(
        IReadOnlyList<Song> songs, double crossfadeSec)
    {
        int rate = songs.Count > 0 ? songs[0].Info.SampleRate : 44100;
        var lengths = new List<long>();
        var openers = new List<Func<IStereoSource>>();
        var gains = new List<double>();
        foreach (var song in songs)
        {
            int native = song.Info.SampleRate;
            long nativeFrames = (long)Math.Round(song.Info.DurationSec * native);
            long trimStart = Math.Clamp((long)Math.Round(song.Entry.TrimStartSec * native), 0, nativeFrames);
            long trimEnd = Math.Clamp((long)Math.Round(song.Entry.TrimEndSec * native), 0, nativeFrames - trimStart);
            long keep = Math.Max(0, nativeFrames - trimStart - trimEnd);
            lengths.Add(native == rate ? keep : (long)Math.Round((double)keep * rate / native));
            string path = song.Entry.Path;
            openers.Add(() =>
            {
                IStereoSource src = new TrimmedSource(new FileSource(path), trimStart, keep);
                return native == rate ? src : new ResampledSource(src, rate);
            });
            gains.Add(song.Entry.GainDb);
        }
        return (new PlaylistTimeline(lengths, crossfadeSec, rate), openers, gains);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A playlist entry together with what probing the file found.</summary>
internal sealed record Song(PlaylistEntry Entry, MusicInfo Info)
{
    public string Title => System.IO.Path.GetFileNameWithoutExtension(Entry.Path);
}

internal sealed record ExportResult(bool Cancelled, double LimiterMinGain, long FramesLimited, long FramesWritten);

/// <summary>
/// A music file decoded on the fly (MP3, WAV, FLAC, M4A, ... via Windows). Mono plays in both ears;
/// files with more than two channels use the first two.
/// </summary>
internal sealed class FileSource : IStereoSource, IDisposable
{
    private readonly AudioFileReader _reader;
    private readonly int _channels;
    private float[] _scratch = Array.Empty<float>();
    private long _pos;

    public FileSource(string path)
    {
        _reader = new AudioFileReader(path);
        _channels = _reader.WaveFormat.Channels;
        SampleRate = _reader.WaveFormat.SampleRate;
        LengthFrames = _reader.Length / sizeof(float) / _channels;
    }

    public int SampleRate { get; }
    public long LengthFrames { get; }

    public long Position
    {
        get => _pos;
        set
        {
            _pos = Math.Clamp(value, 0, LengthFrames);
            _reader.Position = _pos * sizeof(float) * _channels;
        }
    }

    public int Read(float[] left, float[] right, int count)
    {
        int want = count * _channels;
        if (_scratch.Length < want) _scratch = new float[want];
        int got = 0;
        while (got < want)
        {
            int r = _reader.Read(_scratch, got, want - got);
            if (r <= 0) break;
            got += r;
        }
        int frames = got / _channels;
        for (int f = 0; f < frames; f++)
        {
            int i = f * _channels;
            left[f] = _scratch[i];
            right[f] = _channels > 1 ? _scratch[i + 1] : _scratch[i];
        }
        _pos += frames;
        return frames;
    }

    public void Dispose() => _reader.Dispose();
}

/// <summary>
/// Live playback: pulls audio through the entrainment stream as the sound card asks for it, so settings and
/// beat-program changes are heard within a block, with nothing to re-render. Seeking happens on the audio thread
/// at the start of the next block. A changed playlist can be swapped in while playing (<see cref="Replace"/>):
/// the new stream takes over at the same moment with a 20 ms crossfade, instead of restarting the sound card.
/// The player owns its sources and disposes them.
/// </summary>
internal sealed class StreamPlayer : ISampleProvider, IDisposable
{
    private const double SwapFadeSec = 0.020;

    private sealed record Swap(EntrainmentStream Stream, IDisposable? Source, long Frame);

    private EntrainmentStream _stream;
    private IDisposable? _source;
    private EntrainmentStream? _fadeFrom;      // the stream being faded out after a swap
    private IDisposable? _fadeFromSource;
    private int _fadeLeft;
    private readonly int _fadeFrames;
    private Swap? _pendingSwap;
    private readonly PeakLimiter? _limiter;
    private float[] _l = new float[4096], _r = new float[4096], _fl = new float[4096], _fr = new float[4096];
    private long _pendingSeek = -1;
    private readonly object _disposeLock = new();
    private bool _disposed;

    public StreamPlayer(EntrainmentStream stream, IDisposable? source, bool limit)
    {
        _stream = stream;
        _source = source;
        _limiter = limit ? new PeakLimiter(stream.SampleRate) : null;
        _fadeFrames = Math.Max(1, (int)(SwapFadeSec * stream.SampleRate));
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(stream.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }
    public long PositionFrames => Interlocked.Read(ref _pendingSeek) is var p && p >= 0 ? p : _stream.Position;
    public long LengthFrames => (Volatile.Read(ref _pendingSwap)?.Stream ?? _stream).LengthFrames;

    // Fading everything out before stopping by itself (the live "Stop playback" ending).
    private int _stopFadeTotal, _stopFadeLeft = -1;
    private volatile bool _stopRequested;
    private double _stopFadeSec;

    /// <summary>Ends the entrainment early from <paramref name="frame"/> on (see <see cref="EntrainmentStream.EndAt"/>).</summary>
    public void EndEntrainment(long frame) => _stream.EndAt(frame);

    /// <summary>True once an early end has fully faded out.</summary>
    public bool EntrainmentFadedOut => _stream.FadedOut;

    /// <summary>Fades the whole output out over <paramref name="seconds"/>, then ends playback (the sound card stops
    /// as it does at the end of the music).</summary>
    public void FadeOutAndStop(double seconds)
    {
        _stopFadeSec = Math.Max(0.01, seconds);
        _stopRequested = true;
    }

    /// <summary>"Hear original" on every stream the player holds.</summary>
    public bool Bypass
    {
        set
        {
            _stream.Bypass = value;
            if (_fadeFrom != null) _fadeFrom.Bypass = value;
            if (Volatile.Read(ref _pendingSwap) is { } sw) sw.Stream.Bypass = value;
        }
    }

    /// <summary>New settings or beat program for every stream the player holds (safe from any thread).</summary>
    public void Update(BeatProgram program, EntrainmentSettings settings)
    {
        _stream.Update(program, settings);
        _fadeFrom?.Update(program, settings);
        Volatile.Read(ref _pendingSwap)?.Stream.Update(program, settings);
    }

    /// <summary>Asks for a jump; the audio thread does it before the next block.</summary>
    public void Seek(long frame) => Interlocked.Exchange(ref _pendingSeek, Math.Clamp(frame, 0, LengthFrames));

    /// <summary>
    /// Hands over a new stream (e.g. after a playlist edit), already positioned at <paramref name="frame"/>.
    /// The audio thread swaps it in at the next block, catching up for the time it took to prepare.
    /// It must have the same sample rate as the player.
    /// </summary>
    public void Replace(EntrainmentStream stream, IDisposable? source, long frame)
    {
        var old = Interlocked.Exchange(ref _pendingSwap, new Swap(stream, source, frame));
        old?.Source?.Dispose(); // never reached the audio thread
        lock (_disposeLock) if (_disposed) { Interlocked.Exchange(ref _pendingSwap, null)?.Source?.Dispose(); }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        long seek = Interlocked.Exchange(ref _pendingSeek, -1);
        var swap = Interlocked.Exchange(ref _pendingSwap, null);
        if (swap != null)
        {
            // Catch up: the old stream kept playing while the new one was being prepared.
            long behind = (seek >= 0 ? seek : _stream.Position) - swap.Frame;
            if (behind > 0 && behind < WaveFormat.SampleRate * 10L) Skip(swap.Stream, behind);
            else if (seek >= 0) swap.Stream.Seek(seek);
            EndFade();
            _fadeFrom = _stream; _fadeFromSource = _source; _fadeLeft = _fadeFrames;
            _stream = swap.Stream; _source = swap.Source;
            seek = -1;
        }
        if (seek >= 0) { EndFade(); _stream.Seek(seek); }

        int frames = count / 2;
        if (_l.Length < frames) { _l = new float[frames]; _r = new float[frames]; _fl = new float[frames]; _fr = new float[frames]; }
        int n = _stream.Read(_l, _r, frames);
        if (n <= 0) return 0;

        if (_fadeLeft > 0 && _fadeFrom != null)
        {
            int m = _fadeFrom.Read(_fl, _fr, n);
            for (int f = 0; f < n && _fadeLeft > 0; f++, _fadeLeft--)
            {
                double w = 1.0 - (double)_fadeLeft / _fadeFrames; // 0 = old, 1 = new
                float ol = f < m ? _fl[f] : 0f, or = f < m ? _fr[f] : 0f;
                _l[f] = (float)(ol + (_l[f] - ol) * w);
                _r[f] = (float)(or + (_r[f] - or) * w);
            }
            if (_fadeLeft == 0) EndFade();
        }

        _limiter?.Process(_l, _r, n);
        if (_stopRequested && _stopFadeLeft < 0)
        {
            _stopFadeTotal = Math.Max(1, (int)(_stopFadeSec * WaveFormat.SampleRate));
            _stopFadeLeft = _stopFadeTotal;
        }
        if (_stopFadeLeft >= 0)
        {
            if (_stopFadeLeft == 0) return 0; // faded out: playback ends here
            for (int f = 0; f < n; f++)
            {
                float g = _stopFadeLeft > 0 ? (float)_stopFadeLeft / _stopFadeTotal : 0f;
                _l[f] *= g;
                _r[f] *= g;
                if (_stopFadeLeft > 0) _stopFadeLeft--;
            }
        }
        for (int f = 0; f < n; f++)
        {
            buffer[offset + 2 * f] = _l[f];
            buffer[offset + 2 * f + 1] = _r[f];
        }
        return n * 2;
    }

    private static void Skip(EntrainmentStream s, long frames)
    {
        var jl = new float[4096];
        var jr = new float[4096];
        while (frames > 0)
        {
            int n = s.Read(jl, jr, (int)Math.Min(jl.Length, frames));
            if (n == 0) break;
            frames -= n;
        }
    }

    private void EndFade()
    {
        _fadeFromSource?.Dispose();
        _fadeFrom = null; _fadeFromSource = null; _fadeLeft = 0;
    }

    /// <summary>Call after the sound card has stopped pulling audio.</summary>
    public void Dispose()
    {
        lock (_disposeLock) _disposed = true;
        Interlocked.Exchange(ref _pendingSwap, null)?.Source?.Dispose();
        EndFade();
        _source?.Dispose();
        _source = null;
    }
}

/// <summary>
/// Feeds an export: the whole session through the stream and the limiter, as fast as the encoder takes it.
/// The limiter's few milliseconds of look-ahead are trimmed from the start and flushed at the end, so the file
/// lines up exactly with the music.
/// </summary>
internal sealed class ExportProvider : ISampleProvider
{
    private readonly EntrainmentStream _stream;
    private readonly IProgress<double>? _progress;
    private readonly CancellationToken _cancel;
    private float[] _l = new float[8192], _r = new float[8192];
    private float[] _pendL = Array.Empty<float>(), _pendR = Array.Empty<float>();
    private int _pendStart, _pendCount;
    private int _skip;          // limiter latency still to drop from the start
    private bool _flushed;
    private long _lastReport = -1;

    public ExportProvider(IStereoSource source, BeatProgram program, EntrainmentSettings settings,
                          IProgress<double>? progress, CancellationToken cancel)
    {
        _stream = new EntrainmentStream(source, program, settings);
        Limiter = settings.PreventClipping ? new PeakLimiter(source.SampleRate) : null;
        _skip = Limiter?.LatencyFrames ?? 0;
        _progress = progress;
        _cancel = cancel;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }
    public PeakLimiter? Limiter { get; }
    public bool Cancelled { get; private set; }
    public long FramesWritten { get; private set; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_cancel.IsCancellationRequested) { Cancelled = true; return 0; }
        int wantFrames = count / 2;
        int written = 0;
        while (written < wantFrames)
        {
            if (_pendCount == 0 && !Refill()) break;
            int take = Math.Min(_pendCount, wantFrames - written);
            for (int f = 0; f < take; f++)
            {
                buffer[offset + 2 * (written + f)] = _pendL[_pendStart + f];
                buffer[offset + 2 * (written + f) + 1] = _pendR[_pendStart + f];
            }
            _pendStart += take; _pendCount -= take; written += take;
        }
        FramesWritten += written;
        long pct = _stream.LengthFrames > 0 ? _stream.Position * 200 / _stream.LengthFrames : 0;
        if (pct != _lastReport) { _lastReport = pct; _progress?.Report(Math.Min(1.0, pct / 200.0)); }
        return written * 2;
    }

    /// <summary>Processes the next block into the pending buffer. False when everything has been written.</summary>
    private bool Refill()
    {
        int n = _stream.Read(_l, _r, _l.Length);
        if (n == 0)
        {
            if (Limiter == null || _flushed) return false;
            _flushed = true;
            n = Limiter.LatencyFrames;
            if (_l.Length < n) { _l = new float[n]; _r = new float[n]; }
            Limiter.Flush(_l, _r);
        }
        else Limiter?.Process(_l, _r, n);

        int start = Math.Min(_skip, n);
        _skip -= start;
        _pendL = _l; _pendR = _r;
        _pendStart = start;
        _pendCount = n - start;
        return true;
    }
}

/// <summary>
/// Changes a source's sample rate on the fly (WDL resampler, good quality). Seeking repositions the source
/// underneath and restarts the resampler, which settles within a few samples.
/// </summary>
internal sealed class ResampledSource : IStereoSource, IDisposable
{
    private readonly IStereoSource _inner;
    private ISampleProvider _resampler;
    private float[] _scratch = Array.Empty<float>();
    private long _pos;

    public ResampledSource(IStereoSource inner, int outRate)
    {
        _inner = inner;
        SampleRate = outRate;
        LengthFrames = (long)Math.Round((double)inner.LengthFrames * outRate / inner.SampleRate);
        _resampler = Build();
    }

    public int SampleRate { get; }
    public long LengthFrames { get; }

    public long Position
    {
        get => _pos;
        set
        {
            // Restart the resampler a little early and throw away its first output, so its filter is already full
            // when the wanted sample comes out. The restart point is chosen so both rates line up on whole samples,
            // which makes the result match an uninterrupted read.
            long target = Math.Clamp(value, 0, LengthFrames);
            int inRate = _inner.SampleRate, outRate = SampleRate;
            long g = Gcd(inRate, outRate), inStep = inRate / g, outStep = outRate / g;
            long targetIn = target * inRate / outRate;
            long startIn = Math.Max(0, (targetIn - PreRollFrames) / inStep * inStep);
            long startOut = startIn / inStep * outStep;
            _inner.Position = startIn;
            _resampler = Build();
            _pos = startOut;
            var junkL = new float[4096];
            var junkR = new float[4096];
            while (_pos < target)
            {
                int n = Read(junkL, junkR, (int)Math.Min(junkL.Length, target - _pos));
                if (n == 0) break;
            }
        }
    }

    private const long PreRollFrames = 512;
    private static long Gcd(long a, long b) { while (b != 0) (a, b) = (b, a % b); return a; }

    private ISampleProvider Build() => new WdlResamplingSampleProvider(new InterleavedProvider(_inner), SampleRate);

    public int Read(float[] left, float[] right, int count)
    {
        int n = (int)Math.Min(count, LengthFrames - _pos);
        if (n <= 0) return 0;
        int want = n * 2;
        if (_scratch.Length < want) _scratch = new float[want];
        int got = 0;
        while (got < want)
        {
            int r = _resampler.Read(_scratch, got, want - got);
            if (r <= 0) break;
            got += r;
        }
        int frames = got / 2;
        for (int f = 0; f < frames; f++) { left[f] = _scratch[2 * f]; right[f] = _scratch[2 * f + 1]; }
        _pos += frames;
        return frames;
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();

    /// <summary>Presents an <see cref="IStereoSource"/> to NAudio as interleaved stereo floats.</summary>
    private sealed class InterleavedProvider : ISampleProvider
    {
        private readonly IStereoSource _src;
        private float[] _l = new float[4096], _r = new float[4096];
        public InterleavedProvider(IStereoSource src) { _src = src; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(src.SampleRate, 2); }
        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            if (_l.Length < frames) { _l = new float[frames]; _r = new float[frames]; }
            int n = _src.Read(_l, _r, frames);
            for (int f = 0; f < n; f++) { buffer[offset + 2 * f] = _l[f]; buffer[offset + 2 * f + 1] = _r[f]; }
            return n * 2;
        }
    }
}
