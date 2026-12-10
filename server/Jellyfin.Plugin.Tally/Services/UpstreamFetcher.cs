using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tally.Services;

/// <summary>
/// Single upstream-fetch path for the proxy and the prefetch cache.
/// Anti-leech upstreams have contradictory header rules, so this adapts:
/// playlists keep their captured Referer (their endpoints 403 without it),
/// while media/segment URLs are retried with Referer+Origin stripped when the
/// first attempt fails — several CDNs (the fsy.nfl.com family behind the
/// redirect wrappers) actively 404 any request carrying a Referer. Hosts are
/// remembered once learned, and a resident browser relay remains as the last
/// resort for genuinely TLS-fingerprinted upstreams.
/// </summary>
public sealed class UpstreamFetcher
{
    private static readonly string[] MediaMarkers = { "/redirect/", ".ts", ".m4s", ".mp4", ".aac", ".vtt", ".key", ".cmfv", ".cmfa" };
    private static readonly string[] VolatileHeaders = { "Referer", "Origin" };

    /// <summary>The most a buffered fetch (a segment for the cache) reads: far above any real segment.</summary>
    public const int MaxBufferedBytes = 64 * 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly BrowserFetchService _browser;
    private readonly ILogger<UpstreamFetcher> _logger;
    private readonly UpstreamGuard? _guard;

    /// <summary>Learned per-host quirks (strip Referer / browser relay only) — survives restarts.</summary>
    private readonly HostKnowledge _hosts = new();
    private int _hostsLoaded;

    /// <summary>Hosts currently rate-limiting us — fail fast until the cooldown lapses
    /// instead of burning the allowance and extending the throttle.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldown = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"Did not answer" warnings: at most one a minute per host.</summary>
    private readonly HostLogGate _failureLog = new(TimeSpan.FromMinutes(1));

    public UpstreamFetcher(IHttpClientFactory httpClientFactory, BrowserFetchService browser, ILogger<UpstreamFetcher> logger, BrowserRuntime? runtime = null, UpstreamGuard? guard = null)
    {
        _guard = guard;
        _httpClientFactory = httpClientFactory;
        _browser = browser;
        _logger = logger;
        if (runtime != null)
        {
            // the browser finished its first-time setup after the start-up warm-up gave up waiting
            runtime.BecameReady += () => _ = Task.Run(async () =>
            {
                try
                {
                    if (!_browser.IsLaunched)
                    {
                        await WarmAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "JellyTV: relay warm-up after browser setup failed");
                }
            });
        }
    }

    public sealed class FetchOutcome : IDisposable
    {
        public int Status { get; init; }

        public string? ContentType { get; init; }

        /// <summary>Buffered body — set when the browser relay served the request.</summary>
        public byte[]? Body { get; init; }

        /// <summary>Streaming response — set when plain HttpClient served the request. Disposed by caller via this outcome.</summary>
        public HttpResponseMessage? Response { get; init; }

        public bool ViaBrowser => Body != null;

        public void Dispose() => Response?.Dispose();
    }

    private static string? KnowledgePath
        => Plugin.Instance == null ? null : Path.Combine(Plugin.Instance.DataFolderPath, "hosts.json");

    /// <summary>Load what previous runs learned and, if any host needs the browser relay, start the
    /// browser now — launching Chrome on the first viewer's request is what blows Jellyfin's probe budget.</summary>
    public async Task WarmAsync(CancellationToken ct)
    {
        EnsureHostsLoaded();
        if (_hosts.AnyNeedsBrowser)
        {
            var ok = await _browser.WarmAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("JellyTV: browser relay pre-warmed for known hosts: {Ok}", ok);
        }
    }

    private void EnsureHostsLoaded()
    {
        if (Interlocked.Exchange(ref _hostsLoaded, 1) == 0 && KnowledgePath is { } path)
        {
            _hosts.Load(path);
        }
    }

    private void SaveHosts()
    {
        try
        {
            if (KnowledgePath is { } path)
            {
                _hosts.Save(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "JellyTV: could not persist host knowledge");
        }
    }

    /// <summary>True for segment/key/media URLs — the ones anti-leech CDNs gate on.</summary>
    public static bool LooksLikeMedia(Uri uri)
    {
        var p = uri.AbsolutePath;
        if (p.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return MediaMarkers.Any(m => p.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    // A continuous transport stream must stay on the streaming HTTP path. The segment cache and
    // the browser relay both need a finite response before they can return any bytes.
    internal Task<HttpResponseMessage?> OpenContinuousStreamAsync(Uri uri, Dictionary<string, string> headers, CancellationToken ct)
        => SendDotNetAsync(uri, headers, stripVolatile: false, ct);

    /// <summary>Streaming-capable fetch used by the proxy's hot path.</summary>
    public async Task<FetchOutcome> FetchAsync(Uri uri, Dictionary<string, string> headers, CancellationToken ct)
    {
        EnsureHostsLoaded();
        var media = LooksLikeMedia(uri);
        if (media
            && _cooldown.TryGetValue(uri.Host, out var until)
            && DateTimeOffset.UtcNow < until)
        {
            return new FetchOutcome { Status = 503 };
        }

        if (media && _hosts.NeedsBrowser(uri.Host))
        {
            var r0 = await FetchViaBrowserAsync(uri, headers, ct).ConfigureAwait(false);
            if (r0 != null && r0.Status != 0)
            {
                return r0;
            }
            // Relay failed mid-flight — fall through to HttpClient anyway.
        }

        var strip = media && _hosts.StripsReferer(uri.Host);
        var resp = await SendDotNetAsync(uri, headers, strip, ct).ConfigureAwait(false);
        if (resp != null && resp.IsSuccessStatusCode)
        {
            return Streamed(resp);
        }

        if (!media)
        {
            // Playlists: keep the captured Referer, no fallbacks — a legit 404
            // shouldn't burn retries on every player poll.
            var status = resp != null ? (int)resp.StatusCode : 502;
            resp?.Dispose();
            return new FetchOutcome { Status = status };
        }

        var firstStatus = resp != null ? (int)resp.StatusCode : 0;
        resp?.Dispose();
        if (firstStatus == 429)
        {
            _cooldown[uri.Host] = DateTimeOffset.UtcNow.AddSeconds(15);
        }

        // Fallback 1: same request with Referer/Origin stripped — the fsy.nfl.com
        // family 404s any segment request carrying a Referer.
        if (!strip)
        {
            resp = await SendDotNetAsync(uri, headers, stripVolatile: true, ct).ConfigureAwait(false);
            if (resp != null && resp.IsSuccessStatusCode)
            {
                if (_hosts.LearnStripsReferer(uri.Host))
                {
                    _logger.LogInformation("JellyTV: host {Host} rejects Referer on media — stripped (was {Status})", uri.Host, firstStatus);
                    SaveHosts();
                }

                return Streamed(resp);
            }

            if (resp != null && (int)resp.StatusCode == 429)
            {
                _cooldown[uri.Host] = DateTimeOffset.UtcNow.AddSeconds(15);
            }

            resp?.Dispose();
        }

        // Fallback 2: resident-browser relay for genuinely fingerprinted hosts.
        var relayed = await FetchViaBrowserAsync(uri, headers, ct).ConfigureAwait(false);
        if (relayed != null && relayed.Status is >= 200 and < 400)
        {
            if (_hosts.LearnNeedsBrowser(uri.Host))
            {
                _logger.LogInformation("JellyTV: host {Host} requires browser relay (HttpClient got {Status})", uri.Host, firstStatus);
                SaveHosts();
            }

            return relayed;
        }

        // Prefer the real upstream status over a relay transport failure —
        // a status-0 relay result must not mask a meaningful HTTP code.
        if (relayed != null && relayed.Status != 0 && firstStatus == 0)
        {
            return relayed;
        }

        return new FetchOutcome { Status = firstStatus == 0 ? 502 : firstStatus };
    }

    /// <summary>Always-buffered fetch used by prefetch/cache.</summary>
    public async Task<FetchOutcome> FetchBufferedAsync(Uri uri, Dictionary<string, string> headers, CancellationToken ct)
    {
        var outcome = await FetchAsync(uri, headers, ct).ConfigureAwait(false);
        if (outcome.Body != null || outcome.Response == null)
        {
            return outcome;
        }

        using (outcome)
        {
            if (outcome.Status is < 200 or >= 300)
            {
                return new FetchOutcome { Status = outcome.Status };
            }

            // bounded: an upstream must not be able to fill the server's memory with one endless "segment"
            if (outcome.Response.Content.Headers.ContentLength > MaxBufferedBytes)
            {
                return new FetchOutcome { Status = 502 };
            }

            using var ms = new MemoryStream();
            var stream = await outcome.Response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > MaxBufferedBytes)
                    {
                        return new FetchOutcome { Status = 502 };
                    }

                    ms.Write(buffer, 0, read);
                }
            }

            return new FetchOutcome { Status = outcome.Status, ContentType = outcome.ContentType, Body = ms.ToArray() };
        }
    }

    private FetchOutcome Streamed(HttpResponseMessage resp) => new()
    {
        Status = (int)resp.StatusCode,
        ContentType = resp.Content.Headers.ContentType?.MediaType,
        Response = resp
    };

    private async Task<HttpResponseMessage?> SendDotNetAsync(Uri uri, Dictionary<string, string> headers, bool stripVolatile, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("jellytv-proxy");
            var req = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (var kv in headers)
            {
                if ((stripVolatile && VolatileHeaders.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) || !IsSafeHeader(kv.Key, kv.Value))
                {
                    continue;
                }

                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }

            if (!req.Headers.Contains("User-Agent"))
            {
                req.Headers.TryAddWithoutValidation("User-Agent",
                    Plugin.Instance?.Configuration.UserAgent ?? "JellyTV");
            }

            return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // no HTTP response at all (a timeout, a refused or reset connection, TLS): say so, host only (a request the
            // caller gave up on is no failure)
            if (!ct.IsCancellationRequested && _failureLog.ShouldLog(uri.Host, DateTimeOffset.UtcNow))
            {
                _logger.LogWarning("JellyTV: upstream {Host} did not answer: {Error}", uri.Host, DescribeFailure(ex, uri));
            }

            return null;
        }
    }

    /// <summary>A header a source may set on upstream requests: a plain name and a value without line breaks (no
    /// request splitting), and none of the headers that frame the message.</summary>
    public static bool IsSafeHeader(string name, string? value)
        => !string.IsNullOrEmpty(name)
           && name.All(c => c > 32 && c < 127 && c != ':')
           && (value ?? string.Empty).All(c => c != '\r' && c != '\n' && c != '\0')
           && !name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
           && !name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
           && !name.Equals("Connection", StringComparison.OrdinalIgnoreCase);

    /// <summary>"HttpRequestException: Connection refused (SocketException: Connection refused)": the exception's type
    /// and message and its inner one's, with the request's address cut down to its host.</summary>
    public static string DescribeFailure(Exception ex, Uri uri)
    {
        var text = ex.GetType().Name + ": " + ex.Message;
        if (ex.InnerException is { } inner && inner.Message != ex.Message)
        {
            text += " (" + inner.GetType().Name + ": " + inner.Message + ")";
        }

        foreach (var full in new[] { uri.AbsoluteUri, uri.OriginalString, uri.PathAndQuery })
        {
            if (full.Length > 1)
            {
                text = text.Replace(full, full == uri.PathAndQuery ? string.Empty : uri.Host, StringComparison.OrdinalIgnoreCase);
            }
        }

        return text;
    }

    private async Task<FetchOutcome?> FetchViaBrowserAsync(Uri uri, Dictionary<string, string> headers, CancellationToken ct)
    {
        // the browser does not connect through the guarded HTTP client: check the address first (NetworkGuard)
        if (_guard != null && !await _guard.AllowsUriAsync(uri, ct).ConfigureAwait(false))
        {
            return new FetchOutcome { Status = 403 };
        }

        string? origin = null;
        if (headers.TryGetValue("Referer", out var referer)
            && Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
        {
            origin = refUri.GetLeftPart(UriPartial.Authority);
        }

        origin ??= uri.GetLeftPart(UriPartial.Authority);

        var r = await _browser.FetchAsync(uri.ToString(), origin, ct).ConfigureAwait(false);
        if (r == null)
        {
            return null;
        }

        return new FetchOutcome { Status = r.Status, ContentType = r.ContentType, Body = r.Body };
    }
}

/// <summary>Lets a message about a host through at most once per interval.</summary>
public sealed class HostLogGate
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _last = new(StringComparer.OrdinalIgnoreCase);

    public HostLogGate(TimeSpan interval) => Interval = interval;

    public TimeSpan Interval { get; }

    /// <summary>True when a message about <paramref name="host"/> may be logged at <paramref name="now"/> (and counts it).</summary>
    public bool ShouldLog(string host, DateTimeOffset now)
    {
        while (true)
        {
            if (_last.TryGetValue(host, out var last))
            {
                if (now - last < Interval)
                {
                    return false;
                }

                if (_last.TryUpdate(host, now, last))
                {
                    return true;
                }
            }
            else if (_last.TryAdd(host, now))
            {
                return true;
            }
        }
    }
}
