using MindStudio.Engine;
using NAudio.Wave;

namespace MindStudio.App;

/// <summary>
/// Listens to an internet radio station (Shoutcast / Icecast MP3, e.g. DI.FM) on a background thread and feeds the
/// decoded audio into a <see cref="LiveSource"/>.
///
/// <see cref="OpenAsync"/> turns the link into stream addresses (reading a .pls or .m3u if that's what it is),
/// connects, and reads the first MP3 frame to learn the sample rate. <see cref="Start"/> then keeps the audio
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

    /// <summary>Resolves the link and connects to the first server that answers with MP3 audio.</summary>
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
                using var decoder = new Decoder(SampleRate);
                var frame = conn.FirstFrame;
                conn.FirstFrame = null;
                while (!token.IsCancellationRequested)
                {
                    frame ??= Mp3Frame.LoadFromStream(conn.Icy);
                    if (frame == null) throw new EndOfStreamException("The station closed the stream.");
                    decoder.Decode(frame, sink, generation, token);
                    frame = null;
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

    /// <summary>One open connection to a stream server, positioned just after its first MP3 frame.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly HttpResponseMessage _response;
        public IcyStream Icy { get; }
        public Mp3Frame? FirstFrame { get; set; }
        public int SampleRate { get; }
        public string? Name { get; }

        private Connection(HttpResponseMessage response, IcyStream icy, Mp3Frame first, string? name)
        {
            _response = response;
            Icy = icy;
            FirstFrame = first;
            SampleRate = first.SampleRate;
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
                if (type.Contains("aac") || type.Contains("mp4") || type.Contains("ogg") || type.Contains("opus"))
                    throw new NotSupportedException($"This station sends {type} audio. Only MP3 streams are supported for now.");
                int metaInt = Header(response, "icy-metaint") is { } mi && int.TryParse(mi, out int m) ? m : 0;
                string? name = Header(response, "icy-name");
                var raw = await response.Content.ReadAsStreamAsync(timeout.Token);
                var icy = new IcyStream(raw, metaInt, StallTimeout);
                var first = await Task.Run(() => Mp3Frame.LoadFromStream(icy), timeout.Token)
                            ?? throw new IOException("The stream sent no audio.");
                return new Connection(response, icy, first, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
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
        }
    }

    /// <summary>MP3 frames to float samples, with Windows' MP3 decoder (the same one used for MP3 files).</summary>
    private sealed class Decoder : IDisposable
    {
        private readonly int _rate;
        private IMp3FrameDecompressor? _dec;
        private int _channels = -1;
        private readonly byte[] _pcm = new byte[1152 * 2 * 2 * 8];
        private float[] _l = new float[4096], _r = new float[4096];

        public Decoder(int rate) { _rate = rate; }

        public void Decode(Mp3Frame frame, LiveSource sink, int generation, CancellationToken token)
        {
            if (frame.SampleRate != _rate) return; // a stray frame at another rate: skip it
            int ch = frame.ChannelMode == ChannelMode.Mono ? 1 : 2;
            if (_dec == null || ch != _channels)
            {
                _dec?.Dispose();
                _dec = new AcmMp3FrameDecompressor(new Mp3WaveFormat(frame.SampleRate, ch, frame.FrameLength, frame.BitRate));
                _channels = ch;
            }
            int bytes = _dec.DecompressFrame(frame, _pcm, 0);
            int outCh = _dec.OutputFormat.Channels;
            int frames = bytes / (2 * outCh);
            if (frames <= 0 || token.IsCancellationRequested) return;
            if (_l.Length < frames) { _l = new float[frames]; _r = new float[frames]; }
            for (int f = 0; f < frames; f++)
            {
                int i = f * outCh * 2;
                float left = BitConverter.ToInt16(_pcm, i) / 32768f;
                _l[f] = left;
                _r[f] = outCh > 1 ? BitConverter.ToInt16(_pcm, i + 2) / 32768f : left;
            }
            sink.Write(generation, _l, _r, frames);
        }

        public void Dispose() => _dec?.Dispose();
    }
}
