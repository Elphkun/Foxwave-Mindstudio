using MindStudio.Engine;
using NAudio.Wave;

namespace MindStudio.App;

/// <summary>
/// Listens to an internet radio station (Shoutcast / Icecast, MP3 or AAC, e.g. DI.FM) on a background thread and
/// feeds the decoded audio into a <see cref="LiveSource"/>.
///
/// <see cref="OpenAsync"/> turns the link into stream addresses (reading a .pls or .m3u if that's what it is),
/// connects, and decodes the first audio to learn the sample rate. <see cref="Start"/> then keeps the audio
/// flowing. If the connection drops or stalls, it reconnects by itself: the same server first, then the playlist's
/// backup servers, waiting 1, 2, 4 and then 8 seconds between tries, until it's disposed.
///
/// Links may carry a private listen key, so nothing here puts a link in a message or the log without
/// <see cref="StreamLinks.Redact"/>.
/// </summary>
internal sealed class LiveStreamReader : IDisposable
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(10);

    private readonly IReadOnlyList<string> _urls;
    private readonly CancellationTokenSource _cts = new();
    private Connection? _first;
    private volatile Connection? _current;
    private Thread? _thread;

    /// <summary>Plain-words status from the background thread: "Live", "Reconnecting (try 2)…", and so on.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>"Artist - Title" from the station, on the background thread.</summary>
    public event Action<string>? TitleChanged;

    public int SampleRate { get; }
    public string StationName { get; }

    private LiveStreamReader(IReadOnlyList<string> urls, Connection first, string station)
    {
        _urls = urls;
        _first = first;
        SampleRate = first.SampleRate;
        StationName = station;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None })
        {
            Timeout = Timeout.InfiniteTimeSpan, // a stream never finishes; each step has its own timeout instead
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MindStudio/1.0");
        return client;
    }

    /// <summary>Resolves the link and connects to the first server that answers with MP3 or AAC audio.</summary>
    public static async Task<LiveStreamReader> OpenAsync(string link, CancellationToken ct)
    {
        var (urls, title) = await ResolveAsync(link.Trim(), ct);
        Exception? last = null;
        for (int i = 0; i < urls.Count; i++)
        {
            try
            {
                var conn = await Connection.OpenAsync(urls[i], ct);
                // Keep the order, but start from the server that worked.
                var ordered = urls.Skip(i).Concat(urls.Take(i)).ToList();
                return new LiveStreamReader(ordered, conn, title ?? conn.Name ?? "Live stream");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (NotSupportedException) { throw; } // e.g. an AAC station: other servers won't differ
            catch (Exception ex) { last = ex; }
        }
        throw new IOException(urls.Count == 1
            ? $"The stream didn't answer. {StreamLinks.Redact(last?.Message)}"
            : $"None of the stream's {urls.Count} servers answered. {StreamLinks.Redact(last?.Message)}", last);
    }

    /// <summary>A playlist link becomes its list of stream links; any other link is taken to be the stream.</summary>
    private static async Task<(List<string> Urls, string? Title)> ResolveAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("That isn't a web link. Paste the station's .pls link, or its stream link (starting with http).");
        if (!StreamLinks.LooksLikePlaylist(uri.AbsolutePath)) return (new List<string> { link }, null);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        string text;
        try { text = await Http.GetStringAsync(uri, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The playlist link didn't answer within 15 seconds.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException(ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized
                ? "The station refused the playlist link. If it needs a listen key, check the key is current."
                : $"Couldn't download the playlist. {StreamLinks.Redact(ex.Message)}", ex);
        }
        var urls = StreamLinks.ParsePlaylist(text);
        if (urls.Count == 0) throw new IOException("The playlist had no stream links in it.");
        return (urls, StreamLinks.PlaylistTitle(text));
    }

    /// <summary>Starts feeding <paramref name="sink"/> on a background thread.</summary>
    public void Start(LiveSource sink)
    {
        if (_thread != null) throw new InvalidOperationException("Already started.");
        int generation = sink.Generation;
        _thread = new Thread(() => Pump(sink, generation)) { IsBackground = true, Name = "Live stream" };
        _thread.Start();
    }

    private void Pump(LiveSource sink, int generation)
    {
        var token = _cts.Token;
        var conn = _first;
        _first = null;
        int attempt = 0;
        while (!token.IsCancellationRequested)
        {
            if (conn == null)
            {
                attempt++;
                StatusChanged?.Invoke($"Reconnecting (try {attempt})…");
                int waitSec = Math.Min(8, 1 << Math.Min(3, attempt - 1));
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(waitSec))) break;
                string url = _urls[(attempt - 1) % _urls.Count];
                try
                {
                    conn = Connection.OpenAsync(url, token).GetAwaiter().GetResult();
                    if (conn.SampleRate != SampleRate)
                    {
                        // The engine runs at one rate for the whole session; a server at another rate is skipped.
                        conn.Dispose();
                        conn = null;
                        continue;
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested) { conn = null; continue; }
                catch (Exception) { break; }
            }

            _current = conn;
            if (token.IsCancellationRequested) { conn.Dispose(); break; }
            try
            {
                conn.Icy.TitleChanged += OnTitle;
                if (conn.Icy.Title is { } title) OnTitle(title);
                StatusChanged?.Invoke("Live");
                attempt = 0;
                while (!token.IsCancellationRequested)
                {
                    if (!conn.Decoder.DecodeNext(sink, generation, token))
                        throw new EndOfStreamException("The station closed the stream.");
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                AppLog.Error(ex, "Live stream dropped; reconnecting");
            }
            catch (Exception) { /* stopping */ }
            finally
            {
                conn.Icy.TitleChanged -= OnTitle;
                _current = null;
                conn.Dispose();
                conn.Decoder.Dispose();
                conn = null;
            }
        }
    }

    private void OnTitle(string title) => TitleChanged?.Invoke(title);

    /// <summary>Stops listening. Doesn't wait for the background thread; closing the connection ends its read.</summary>
    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _first?.Dispose();
        _first = null;
        _current?.Dispose();
    }

    /// <summary>One open connection to a stream server, with its decoder ready (the first audio already decoded).</summary>
    private sealed class Connection : IDisposable
    {
        private readonly HttpResponseMessage _response;
        public IcyStream Icy { get; }
        public IStreamDecoder Decoder { get; }
        public int SampleRate => Decoder.SampleRate;
        public string? Name { get; }

        private Connection(HttpResponseMessage response, IcyStream icy, IStreamDecoder decoder, string? name)
        {
            _response = response;
            Icy = icy;
            Decoder = decoder;
            Name = name;
        }

        public static async Task<Connection> OpenAsync(string url, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Icy-MetaData", "1"); // ask for song titles inside the stream
            HttpResponseMessage response;
            try { response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("The stream server didn't answer within 15 seconds.");
            }
            try
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
                    throw new IOException("The station refused the connection. If it needs a listen key, check the key is current.");
                response.EnsureSuccessStatusCode();
                string type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                if (type.Contains("mp4") || type.Contains("ogg") || type.Contains("opus") || type.Contains("flac") || type.Contains("mpegurl"))
                    throw new NotSupportedException($"This station sends {type} audio. MP3 and AAC streams are supported.");
                bool aac = type.Contains("aac");
                int metaInt = Header(response, "icy-metaint") is { } mi && int.TryParse(mi, out int m) ? m : 0;
                string? name = Header(response, "icy-name");
                var raw = await response.Content.ReadAsStreamAsync(timeout.Token);
                var icy = new IcyStream(raw, metaInt, StallTimeout);
                IStreamDecoder decoder = await Task.Run<IStreamDecoder>(
                    () => aac ? new AacStreamDecoder(icy) : new Mp3StreamDecoder(icy), timeout.Token);
                return new Connection(response, icy, decoder, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private static string? Header(HttpResponseMessage r, string name) =>
            r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? v.FirstOrDefault() : null;

        public void Dispose()
        {
            try { Icy.Dispose(); } catch (Exception) { }
            try { _response.Dispose(); } catch (Exception) { }
            // The decoder is left to the thread that uses it (see Pump), so it's never freed mid-decode.
        }
    }

    /// <summary>Turns a stream's frames into float samples for the <see cref="LiveSource"/>.</summary>
    private interface IStreamDecoder : IDisposable
    {
        int SampleRate { get; }

        /// <summary>Reads and decodes the next frame into <paramref name="sink"/>. False at the end of the stream.</summary>
        bool DecodeNext(LiveSource sink, int generation, CancellationToken token);
    }

    /// <summary>Interleaved 16-bit PCM to left and right (mono to both; past two channels, the first two).</summary>
    private sealed class PcmSplitter
    {
        private float[] _l = new float[4096], _r = new float[4096];

        public void Write(byte[] pcm, int bytes, int channels, LiveSource sink, int generation, CancellationToken token)
        {
            int frames = bytes / (2 * channels);
            if (frames <= 0 || token.IsCancellationRequested) return;
            if (_l.Length < frames) { _l = new float[frames]; _r = new float[frames]; }
            for (int f = 0; f < frames; f++)
            {
                int i = f * channels * 2;
                float left = BitConverter.ToInt16(pcm, i) / 32768f;
                _l[f] = left;
                _r[f] = channels > 1 ? BitConverter.ToInt16(pcm, i + 2) / 32768f : left;
            }
            sink.Write(generation, _l, _r, frames);
        }
    }

    /// <summary>MP3 frames to samples, with Windows' MP3 decoder (the same one used for MP3 files).</summary>
    private sealed class Mp3StreamDecoder : IStreamDecoder
    {
        private readonly IcyStream _icy;
        private Mp3Frame? _pending;
        private IMp3FrameDecompressor? _dec;
        private int _channels = -1;
        private readonly byte[] _pcm = new byte[1152 * 2 * 2 * 8];
        private readonly PcmSplitter _split = new();

        /// <summary>Reads the first frame, to learn the sample rate.</summary>
        public Mp3StreamDecoder(IcyStream icy)
        {
            _icy = icy;
            _pending = Mp3Frame.LoadFromStream(icy) ?? throw new IOException("The stream sent no audio.");
            SampleRate = _pending.SampleRate;
        }

        public int SampleRate { get; }

        public bool DecodeNext(LiveSource sink, int generation, CancellationToken token)
        {
            var frame = _pending ?? Mp3Frame.LoadFromStream(_icy);
            _pending = null;
            if (frame == null) return false;
            if (frame.SampleRate != SampleRate) return true; // a stray frame at another rate: skip it
            int ch = frame.ChannelMode == ChannelMode.Mono ? 1 : 2;
            if (_dec == null || ch != _channels)
            {
                _dec?.Dispose();
                _dec = new AcmMp3FrameDecompressor(new Mp3WaveFormat(frame.SampleRate, ch, frame.FrameLength, frame.BitRate));
                _channels = ch;
            }
            int bytes = _dec.DecompressFrame(frame, _pcm, 0);
            _split.Write(_pcm, bytes, _dec.OutputFormat.Channels, sink, generation, token);
            return true;
        }

        public void Dispose() => _dec?.Dispose();
    }

    /// <summary>AAC (ADTS) frames to samples, with Windows' AAC decoder. Covers AAC-LC and HE-AAC (AAC+).</summary>
    private sealed class AacStreamDecoder : IStreamDecoder
    {
        private readonly AdtsReader _reader;
        private readonly AacDecoder _dec;
        private readonly PcmSplitter _split = new();
        private byte[]? _pendingPcm;
        private int _pendingBytes;

        /// <summary>Decodes until the first sound comes out, which settles the real sample rate (HE-AAC doubles it).</summary>
        public AacStreamDecoder(IcyStream icy)
        {
            _reader = new AdtsReader(icy);
            var frame = _reader.ReadFrame(out var header) ?? throw new IOException("The stream sent no audio.");
            _dec = new AacDecoder(header);
            try
            {
                for (int tries = 0; tries < 50; tries++)
                {
                    int bytes = _dec.Decode(frame);
                    if (bytes > 0)
                    {
                        _pendingPcm = _dec.Output.AsSpan(0, bytes).ToArray();
                        _pendingBytes = bytes;
                        SampleRate = _dec.SampleRate;
                        return;
                    }
                    frame = _reader.ReadFrame(out _) ?? throw new IOException("The stream ended before any sound.");
                }
                throw new IOException("The AAC stream didn't decode to any sound.");
            }
            catch
            {
                _dec.Dispose();
                throw;
            }
        }

        public int SampleRate { get; }

        public bool DecodeNext(LiveSource sink, int generation, CancellationToken token)
        {
            if (_pendingPcm != null)
            {
                _split.Write(_pendingPcm, _pendingBytes, _dec.Channels, sink, generation, token);
                _pendingPcm = null;
                return true;
            }
            var frame = _reader.ReadFrame(out _);
            if (frame == null) return false;
            int bytes = _dec.Decode(frame);
            if (_dec.SampleRate != SampleRate) throw new IOException("The AAC stream changed its sample rate.");
            _split.Write(_dec.Output, bytes, _dec.Channels, sink, generation, token);
            return true;
        }

        public void Dispose() => _dec.Dispose();
    }
}
