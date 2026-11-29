using System.Text;
using System.Text.RegularExpressions;

namespace MindStudio.Engine;

/// <summary>
/// Reading internet-radio links: playlists (.pls / .m3u) that point at the real stream, and hiding the private
/// part of a link (a DI.FM listen key, for example) before anything is logged or shown in an error.
/// </summary>
public static class StreamLinks
{
    /// <summary>Whether a link's path names a playlist file rather than the stream itself.</summary>
    public static bool LooksLikePlaylist(string path)
    {
        string p = path.ToLowerInvariant();
        return p.EndsWith(".pls") || p.EndsWith(".m3u");
    }

    /// <summary>
    /// The stream links in a playlist, in order. A .pls lists them as File1=, File2=, ... (the extras are backup
    /// servers); an .m3u lists one per line. Anything that isn't an http(s) link is ignored.
    /// </summary>
    public static List<string> ParsePlaylist(string text)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Any(l => l.Equals("[playlist]", StringComparison.OrdinalIgnoreCase)))
        {
            var entries = new List<(int Index, string Url)>();
            foreach (var line in lines)
            {
                var m = Regex.Match(line, @"^File(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                if (m.Success && IsWebLink(m.Groups[2].Value.Trim()))
                    entries.Add((int.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim()));
            }
            return entries.OrderBy(e => e.Index).Select(e => e.Url).Distinct().ToList();
        }
        return lines.Where(l => !l.StartsWith('#') && IsWebLink(l)).Distinct().ToList();
    }

    /// <summary>The station's name from a .pls (Title1=), if it has one.</summary>
    public static string? PlaylistTitle(string text)
    {
        var m = Regex.Match(text, @"^\s*Title\d*\s*=\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
    }

    /// <summary>Stands in for the private key in a link that's saved or shown.</summary>
    public const string KeyPlaceholder = "{key}";

    /// <summary>
    /// Splits a private key off a link: <c>...?listen_key=abc</c> becomes <c>...?listen_key={key}</c> and
    /// <c>...?abc</c> (DI.FM's direct links) becomes <c>...?{key}</c>. Returns a null key when there is none.
    /// </summary>
    public static (string Link, string? Key) SplitKey(string link)
    {
        var m = Regex.Match(link, @"([?&](?:listen_key|key|token|apikey|api_key)=)([^&\s]+)", RegexOptions.IgnoreCase);
        if (m.Success && m.Groups[2].Value != KeyPlaceholder)
        {
            string key = Uri.UnescapeDataString(m.Groups[2].Value);
            return (link[..m.Groups[2].Index] + KeyPlaceholder + link[(m.Groups[2].Index + m.Groups[2].Length)..], key);
        }
        var bare = Regex.Match(link, @"^(https?://[^\s?]+\?)([A-Za-z0-9]{8,})$", RegexOptions.IgnoreCase);
        if (bare.Success) return (bare.Groups[1].Value + KeyPlaceholder, bare.Groups[2].Value);
        return (link, null);
    }

    /// <summary>Whether a link needs a saved key put back in before use.</summary>
    public static bool NeedsKey(string link) => link.Contains(KeyPlaceholder, StringComparison.Ordinal);

    /// <summary>Puts the key back into a link from <see cref="SplitKey"/>.</summary>
    public static string InsertKey(string link, string key) =>
        link.Replace(KeyPlaceholder, Uri.EscapeDataString(key), StringComparison.Ordinal);

    public static bool IsWebLink(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Replaces private parts of any links in <paramref name="text"/> with "xxxx": key-like query values
    /// (listen_key=, key=, token=, ...) and a bare query such as DI.FM's "...?0123abcd" stream links.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        text = Regex.Replace(text, @"([?&](?:listen_key|key|token|auth|password|pass|apikey|api_key)=)[^&\s""'<>]+", "$1xxxx", RegexOptions.IgnoreCase);
        // A query with no '=' at all is a bare key (DI.FM's direct links).
        text = Regex.Replace(text, @"(https?://[^\s?""'<>]+\?)([^\s=&""'<>]+)(?=$|[\s""'<>])", "$1xxxx", RegexOptions.IgnoreCase);
        return text;
    }
}

/// <summary>
/// Wraps an internet-radio stream: takes out the song-title blocks that Shoutcast/Icecast servers tuck in every
/// <c>metaInt</c> bytes (so the MP3 decoder only sees audio), and always fills a read completely unless the stream
/// ends, which the MP3 frame reader needs. A read that waits longer than the timeout throws, so a stalled
/// connection is noticed instead of hanging.
/// </summary>
public sealed class IcyStream : Stream
{
    private readonly Stream _inner;
    private readonly int _metaInt;
    private readonly TimeSpan? _timeout;
    private int _untilMeta;
    private long _pos;
    private readonly byte[] _one = new byte[1];

    public IcyStream(Stream inner, int metaInt, TimeSpan? readTimeout = null)
    {
        _inner = inner;
        _metaInt = Math.Max(0, metaInt);
        _untilMeta = _metaInt;
        _timeout = readTimeout;
    }

    /// <summary>The latest "Artist - Title" the server sent, if any.</summary>
    public string? Title { get; private set; }

    /// <summary>Raised on the reading thread when the title changes.</summary>
    public event Action<string>? TitleChanged;

    public override int Read(byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            if (_metaInt > 0 && _untilMeta == 0)
            {
                if (!ReadMetadata()) break;
                _untilMeta = _metaInt;
                continue;
            }
            int want = count - total;
            if (_metaInt > 0) want = Math.Min(want, _untilMeta);
            int n = ReadInner(buffer, offset + total, want);
            if (n <= 0) break;
            total += n;
            if (_metaInt > 0) _untilMeta -= n;
        }
        _pos += total;
        return total;
    }

    private bool ReadMetadata()
    {
        if (!ReadExactly(_one, 1)) return false;
        int len = _one[0] * 16;
        if (len == 0) return true;
        var block = new byte[len];
        if (!ReadExactly(block, len)) return false;
        string? title = ParseTitle(Decode(block));
        if (title != null && title != Title)
        {
            Title = title;
            TitleChanged?.Invoke(title);
        }
        return true;
    }

    private bool ReadExactly(byte[] buf, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = ReadInner(buf, got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    private int ReadInner(byte[] buffer, int offset, int count)
    {
        if (_timeout is not { } t) return _inner.Read(buffer, offset, count);
        using var cts = new CancellationTokenSource(t);
        try { return _inner.ReadAsync(buffer.AsMemory(offset, count), cts.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"The stream sent nothing for {t.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>Titles are usually UTF-8, sometimes Latin-1.</summary>
    private static string Decode(byte[] block)
    {
        int end = Array.IndexOf(block, (byte)0);
        if (end < 0) end = block.Length;
        try { return new UTF8Encoding(false, true).GetString(block, 0, end); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(block, 0, end); }
    }

    /// <summary>Pulls the title out of a block such as <c>StreamTitle='Artist - Title';StreamUrl='';</c>.</summary>
    public static string? ParseTitle(string meta)
    {
        const string key = "StreamTitle='";
        int i = meta.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        int j = meta.IndexOf("';", i, StringComparison.Ordinal);
        if (j < 0) j = meta.LastIndexOf('\'');
        if (j < i) return null;
        string t = meta[i..j].Trim();
        return t.Length > 0 ? t : null;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Live audio for the entrainment engine. A network thread writes decoded audio in; the sound card's thread reads
/// it out. It never ends and never returns fewer frames than asked for: when the buffer runs dry it hands back
/// silence (fading the music out over 20 ms just before it runs out, and back in afterwards), so a network hiccup
/// can't stop playback or click. The beat program keeps running through the silence.
///
/// It waits for <see cref="StartSec"/> of audio before the first sound, and <see cref="ResumeSec"/> after a dropout.
/// The buffer holds at most <see cref="CapacitySec"/>; if a server sends faster than the sound card plays, the
/// oldest audio is dropped.
///
/// Drift: the station's clock and the sound card's never run at exactly the same speed, so over hours the buffer
/// slowly fills up or drains. When it has stayed (on a slow average) more than <see cref="DriftHighSec"/> above
/// the start level, 20 ms is skipped; when it sinks below <see cref="DriftLowSec"/>, 20 ms is played twice. Either
/// way the jump is crossfaded over 20 ms, and it happens at most every <see cref="CorrectionGapSec"/> seconds.
/// </summary>
public sealed class LiveSource : IStereoSource
{
    public const double DefaultStartSec = 3.0, ResumeSec = 1.0, CapacitySec = 15.0, FadeSec = 0.02;
    public const double DriftHighSec = 2.0, DriftLowSec = 0.5, CorrectionGapSec = 5.0, AverageSec = 5.0;

    private readonly object _gate = new();
    private readonly float[] _l, _r;
    private readonly int _cap, _fadeFrames, _startFrames, _resumeFrames;
    private long _written, _read;   // frames written / read in total; buffered = _written - _read
    private bool _playing, _everPlayed;
    private double _gain;
    private long _pos;
    private int _generation;

    // Drift correction.
    private double _avg = -1;       // slow average of the buffered frames (-1 = not started)
    private long _sinceCorrection;  // frames played since the last skip or repeat
    private int _xfLeft;            // crossfade frames still to go
    private long _xfOffset;         // where the crossfade jumps to: +frames skips ahead, -frames repeats

    public LiveSource(int sampleRate, double startSec = DefaultStartSec)
    {
        SampleRate = sampleRate;
        StartSec = Math.Clamp(startSec, 0.5, CapacitySec - DriftHighSec - 1);
        _cap = (int)(CapacitySec * sampleRate);
        _l = new float[_cap];
        _r = new float[_cap];
        _fadeFrames = Math.Max(1, (int)(FadeSec * sampleRate));
        _startFrames = (int)(StartSec * sampleRate);
        _resumeFrames = (int)(Math.Min(ResumeSec, StartSec) * sampleRate);
    }

    public int SampleRate { get; }

    /// <summary>Seconds buffered before the first sound (and the level drift correction aims to stay near).</summary>
    public double StartSec { get; }

    /// <summary>Endless: the engine never reaches an end, and its end-of-music fade never starts.</summary>
    public long LengthFrames => long.MaxValue / 4;

    /// <summary>Frames handed out so far (silence included). A live stream can't seek, so setting it does nothing.</summary>
    public long Position { get => Interlocked.Read(ref _pos); set { } }

    /// <summary>Seconds of audio waiting to be played.</summary>
    public double BufferedSec { get { lock (_gate) return (double)(_written - _read) / SampleRate; } }

    /// <summary>Times the buffer ran dry while playing.</summary>
    public int Dropouts { get; private set; }

    /// <summary>Frames thrown away because the buffer was full.</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>Drift corrections made: 20 ms skipped (buffer too full) or played twice (too empty).</summary>
    public int Skips { get; private set; }
    public int Repeats { get; private set; }

    /// <summary>Whether real audio (not waiting silence) is coming out.</summary>
    public bool IsPlayingAudio { get { lock (_gate) return _playing; } }

    /// <summary>Changes every <see cref="Clear"/>. A writer passes the value it started with, so a writer from
    /// before the clear (a connection that's closing) can't sneak old audio in.</summary>
    public int Generation { get { lock (_gate) return _generation; } }

    /// <summary>Empties the buffer and waits for <see cref="StartSec"/> again (used for pause and reconnect-on-resume).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _read = _written;
            _playing = false;
            _everPlayed = false;
            _gain = 0;
            _avg = -1;
            _xfLeft = 0;
            _sinceCorrection = 0;
            _generation++;
        }
    }

    /// <summary>Adds decoded audio. Safe to call from the network thread while the sound card reads.</summary>
    public void Write(int generation, float[] left, float[] right, int count)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            if (generation != _generation) return;
            int skip = 0;
            if (count > _cap) { skip = count - _cap; DroppedFrames += skip; count = _cap; }
            long overflow = _written - _read + count - _cap;
            if (overflow > 0)
            {
                _read += overflow;
                DroppedFrames += overflow;
                _xfLeft = 0; // a crossfade in progress may point at audio that's just been overwritten
            }
            for (int i = 0; i < count; i++)
            {
                int at = (int)((_written + i) % _cap);
                _l[at] = left[skip + i];
                _r[at] = right[skip + i];
            }
            _written += count;
        }
    }

    public int Read(float[] left, float[] right, int count)
    {
        lock (_gate)
        {
            if (_playing) ConsiderDrift(count);
            for (int i = 0; i < count; i++)
            {
                long avail = _written - _read;
                if (!_playing && avail >= (_everPlayed ? _resumeFrames : _startFrames))
                {
                    _playing = true;
                    _everPlayed = true;
                }
                if (_playing && avail > 0)
                {
                    // During a skip the audio ahead is used up faster, so count from where the skip lands.
                    long ahead = _xfLeft > 0 && _xfOffset > 0 ? avail - _xfOffset : avail;
                    if (ahead <= 0) { _xfLeft = 0; ahead = avail; }
                    // Fade in after a start or dropout; fade out over the last 20 ms before the buffer runs dry.
                    _gain = Math.Min(Math.Min(1.0, _gain + 1.0 / _fadeFrames), (double)(ahead - 1) / _fadeFrames);
                    int at = (int)(_read % _cap);
                    double vl = _l[at], vr = _r[at];
                    if (_xfLeft > 0)
                    {
                        int to = (int)(((_read + _xfOffset) % _cap + _cap) % _cap);
                        double w = 1.0 - (double)_xfLeft / _fadeFrames;
                        vl += (_l[to] - vl) * w;
                        vr += (_r[to] - vr) * w;
                    }
                    left[i] = (float)(vl * _gain);
                    right[i] = (float)(vr * _gain);
                    _read++;
                    if (_xfLeft > 0 && --_xfLeft == 0) _read = Math.Min(_written, _read + _xfOffset); // carry on from where the crossfade went
                    if (_written - _read <= 0) { _playing = false; _gain = 0; _xfLeft = 0; Dropouts++; }
                }
                else
                {
                    left[i] = 0f;
                    right[i] = 0f;
                }
            }
            _sinceCorrection += count;
        }
        Interlocked.Add(ref _pos, count);
        return count;
    }

    /// <summary>Keeps a slow average of how full the buffer is, and starts a skip or repeat when it strays.</summary>
    private void ConsiderDrift(int count)
    {
        long avail = _written - _read;
        double a = 1.0 - Math.Exp(-count / (AverageSec * SampleRate));
        _avg = _avg < 0 ? avail : _avg + a * (avail - _avg);
        if (_xfLeft > 0 || _sinceCorrection < CorrectionGapSec * SampleRate) return;

        long jump = _fadeFrames; // 20 ms
        if (_avg > (StartSec + DriftHighSec) * SampleRate && avail > 2 * jump + _fadeFrames)
        {
            _xfOffset = jump;
            _xfLeft = _fadeFrames;
            _sinceCorrection = 0;
            Skips++;
        }
        else if (_avg < DriftLowSec * SampleRate && avail > 2 * _fadeFrames && _read - jump >= _written - _cap)
        {
            _xfOffset = -jump;
            _xfLeft = _fadeFrames;
            _sinceCorrection = 0;
            Repeats++;
        }
    }
}

/// <summary>What an AAC frame's ADTS header says: the sample rate, channels and the frame's length in bytes.</summary>
public readonly record struct AdtsHeader(int SampleRate, int Channels, int FrameLength, int Profile);

/// <summary>
/// Reads AAC audio frames (ADTS, the form internet radio sends AAC in) one at a time from a stream, finding the
/// start of a frame even when joining mid-frame. Reads only what each frame needs, so audio flows as it arrives.
/// </summary>
public sealed class AdtsReader
{
    private static readonly int[] Rates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
    private const int MaxSearchBytes = 1 << 20;

    private readonly Stream _s;
    private readonly byte[] _buf = new byte[16384];
    private int _start, _end;

    public AdtsReader(Stream s) { _s = s; }

    /// <summary>Reads a 7-byte ADTS header, if <paramref name="h"/> starts with a valid one.</summary>
    public static bool TryParse(ReadOnlySpan<byte> h, out AdtsHeader header)
    {
        header = default;
        if (h.Length < 7) return false;
        if (h[0] != 0xFF || (h[1] & 0xF6) != 0xF0) return false; // 12-bit sync word, layer 00
        int profile = (h[2] >> 6) & 3;
        int rateIndex = (h[2] >> 2) & 0xF;
        if (rateIndex >= Rates.Length) return false;
        int channels = ((h[2] & 1) << 2) | (h[3] >> 6);
        int length = ((h[3] & 3) << 11) | (h[4] << 3) | (h[5] >> 5);
        int headerLength = (h[1] & 1) == 1 ? 7 : 9; // 9 when a checksum follows
        if (length <= headerLength) return false;
        header = new AdtsHeader(Rates[rateIndex], channels, length, profile);
        return true;
    }

    /// <summary>The next whole frame (header included), or null at the end of the stream.</summary>
    public byte[]? ReadFrame(out AdtsHeader header)
    {
        int skipped = 0;
        while (true)
        {
            if (!Fill(7)) { header = default; return null; }
            if (TryParse(_buf.AsSpan(_start, 7), out header))
            {
                if (!Fill(header.FrameLength)) return null;
                var frame = _buf.AsSpan(_start, header.FrameLength).ToArray();
                _start += header.FrameLength;
                return frame;
            }
            _start++;
            if (++skipped > MaxSearchBytes) throw new InvalidDataException("No AAC audio found in the stream.");
        }
    }

    /// <summary>Makes sure at least <paramref name="need"/> bytes are buffered, reading no more than that.</summary>
    private bool Fill(int need)
    {
        if (_end - _start >= need) return true;
        if (_start > 0)
        {
            Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        while (_end < need)
        {
            int n = _s.Read(_buf, _end, need - _end);
            if (n <= 0) return false;
            _end += n;
        }
        return true;
    }
}
