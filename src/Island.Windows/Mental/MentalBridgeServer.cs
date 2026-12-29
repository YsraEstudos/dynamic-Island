using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Island.Core.Mental;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Mental;

/// <summary>
/// On-demand, ultra-lightweight HTTPS server (<c>https://127.0.0.1:47655/</c>) backed by
/// <see cref="TcpListener"/> + <see cref="SslStream"/>.
/// <list type="bullet">
/// <item><b>Zero idle cost:</b> does NOT start at app launch. Starts only when the user clicks
/// "Abrir Rotina Blindada" in the Dynamic Island right-click menu.</item>
/// <item><b>Auto-shutdown:</b> closes automatically 3 s after the browser tab sends <c>/api/mental/bye</c>
/// (pagehide) or after 90 s without requests, freeing sockets, threads and memory.</item>
/// <item><b>Static + API in one process:</b> serves the built <c>dist/</c> bundle with in-memory gzip cache
/// and the <c>/api/mental/*</c> JSON endpoints. No Node.js, no Vite, no netsh, no admin.</item>
/// </list>
/// </summary>
public sealed class MentalBridgeServer : IDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ByeGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleCheckPeriod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClientTtl = TimeSpan.FromSeconds(30);
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed record CachedAsset(byte[] Raw, byte[] Gzip, string ContentType, bool Immutable);

    private readonly MentalTracker _tracker;
    private readonly int _port;
    private readonly string? _staticRoot;
    private readonly bool _trustCertificate;
    private readonly Action? _openTwitterUrl;
    private readonly ILogger<MentalBridgeServer>? _log;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, CachedAsset> _assetCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _activeClients = new(StringComparer.Ordinal);

    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private CancellationTokenSource? _cts;
    private Timer? _idleTimer;
    private Timer? _byeTimer;
    private long _lastRequestTicks;
    private bool _disposed;

    public MentalBridgeServer(
        MentalTracker tracker,
        int port = MentalRules.DefaultBridgePort,
        string? staticRoot = null,
        ILogger<MentalBridgeServer>? log = null,
        bool trustCertificate = true,
        Action? openTwitterUrl = null)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _port = port;
        _staticRoot = staticRoot ?? ResolveDefaultStaticRoot();
        _trustCertificate = trustCertificate;
        _openTwitterUrl = openTwitterUrl;
        _log = log;
    }

    public int Port => _port;
    public string BaseUrl => $"https://127.0.0.1:{_port}/";
    public string? StaticRoot => _staticRoot;

    public bool IsRunning
    {
        get { lock (_gate) return _listener is not null; }
    }

    public event Action<bool>? RunningChanged;

    public static string? ResolveDefaultStaticRoot()
    {
        string localCopy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DynamicIsland",
            "rotina-blindada");
        if (File.Exists(Path.Combine(localCopy, "index.html"))) return localCopy;

        string projectDist = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "OneDrive", "Desktop", "Projetos", "rotina-blindada-—-foco-tdah", "dist");
        if (File.Exists(Path.Combine(projectDist, "index.html"))) return projectDist;

        return null;
    }

    /// <summary>Starts the HTTPS listener on demand (idempotent). Returns true if listening.</summary>
    public bool Start()
    {
        bool started = false;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_listener is not null)
            {
                CancelByeTimerLocked();
                TouchActivityLocked();
                return true;
            }

            try
            {
                _certificate ??= LocalTlsCertificate.LoadOrCreate(tryTrustInCurrentUserRoot: _trustCertificate, _log);
                var listener = new TcpListener(IPAddress.Loopback, _port);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                listener.Start(16);

                var cts = new CancellationTokenSource();
                _listener = listener;
                _cts = cts;
                TouchActivityLocked();
                _idleTimer = new Timer(_ => CheckIdle(), null, IdleCheckPeriod, IdleCheckPeriod);
                _ = Task.Run(() => AcceptLoopAsync(listener, _certificate, cts.Token));
                started = true;
                _log?.LogInformation("Mental HTTPS server started on {Url} (static: {Root})", BaseUrl, _staticRoot ?? "none");
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Mental HTTPS server could not start on {Url}", BaseUrl);
                StopLocked();
                return false;
            }
        }

        if (started) RunningChanged?.Invoke(true);
        return true;
    }

    /// <summary>Stops the HTTPS listener immediately and clears cached static assets to free memory.</summary>
    public void Stop()
    {
        bool stopped;
        lock (_gate)
        {
            stopped = StopLocked();
        }

        if (stopped)
        {
            _log?.LogInformation("Mental HTTPS server stopped (idle/manual).");
            RunningChanged?.Invoke(false);
        }
    }

    private bool StopLocked()
    {
        if (_listener is null) return false;

        CancelByeTimerLocked();
        try { _idleTimer?.Dispose(); } catch { }
        _idleTimer = null;

        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _assetCache.Clear();
        return true;
    }

    private void TouchActivityLocked() => Interlocked.Exchange(ref _lastRequestTicks, DateTimeOffset.UtcNow.Ticks);

    private void CancelByeTimerLocked()
    {
        try { _byeTimer?.Dispose(); } catch { }
        _byeTimer = null;
    }

    private bool HasActiveClients(DateTimeOffset now)
    {
        long cutoffTicks = (now - ClientTtl).Ticks;
        bool any = false;
        foreach (var kv in _activeClients)
        {
            if (kv.Value < cutoffTicks)
            {
                _activeClients.TryRemove(kv.Key, out _);
            }
            else
            {
                any = true;
            }
        }
        return any;
    }

    private bool ShouldKeepAlive(DateTimeOffset now) =>
        _tracker.IsTwitterSessionActive || HasActiveClients(now);

    private void ScheduleByeShutdown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (ShouldKeepAlive(now)) return;

        lock (_gate)
        {
            if (_listener is null || _disposed) return;
            CancelByeTimerLocked();
            _byeTimer = new Timer(_ =>
            {
                if (ShouldKeepAlive(DateTimeOffset.UtcNow)) return;
                long lastTicks = Interlocked.Read(ref _lastRequestTicks);
                if (DateTimeOffset.UtcNow - new DateTimeOffset(lastTicks, TimeSpan.Zero) >= ByeGracePeriod - TimeSpan.FromMilliseconds(250))
                {
                    Stop();
                }
            }, null, ByeGracePeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private void CheckIdle()
    {
        if (_tracker.IsTwitterSessionActive) return;
        long lastTicks = Interlocked.Read(ref _lastRequestTicks);
        if (DateTimeOffset.UtcNow - new DateTimeOffset(lastTicks, TimeSpan.Zero) >= IdleTimeout)
        {
            Stop();
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, X509Certificate2 cert, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, cert, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "Mental HTTPS accept error.");
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, X509Certificate2 cert, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                }, handshakeCts.Token).ConfigureAwait(false);

                await ProcessHttpStreamAsync(ssl, ct).ConfigureAwait(false);
                await ssl.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException)
            {
                _log?.LogDebug(ex, "Mental HTTPS client handshake/IO error.");
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "Mental HTTPS client error.");
            }
        }
    }

    internal async Task ProcessHttpStreamAsync(Stream stream, CancellationToken ct)
    {
        // Parse a single HTTP/1.1 request per connection (Connection: close keeps socket pool tiny).
        var request = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
        if (request is null) return;

        lock (_gate)
        {
            TouchActivityLocked();
            if (!string.Equals(request.Path, "/api/mental/bye", StringComparison.OrdinalIgnoreCase))
            {
                CancelByeTimerLocked();
            }
        }

        await RouteRequestAsync(stream, request, ct).ConfigureAwait(false);
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private static async Task<HttpRequestData?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var headerMs = new MemoryStream();
        int headerEnd = -1;

        while (headerMs.Length < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return null;
            headerMs.Write(buffer, 0, read);
            headerEnd = FindHeaderEnd(headerMs.GetBuffer(), (int)headerMs.Length);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        byte[] all = headerMs.GetBuffer();
        int totalLen = (int)headerMs.Length;
        string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;

        string method = requestLine[0].ToUpperInvariant();
        string rawTarget = requestLine[1];
        int qIdx = rawTarget.IndexOf('?');
        string path = Uri.UnescapeDataString(qIdx >= 0 ? rawTarget[..qIdx] : rawTarget);
        var query = ParseQueryString(qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var clStr))
        {
            int.TryParse(clStr, out contentLength);
            contentLength = Math.Clamp(contentLength, 0, MaxBodyBytes);
        }

        int bodyStart = headerEnd + 4;
        int alreadyRead = Math.Max(0, totalLen - bodyStart);
        byte[] body = contentLength == 0 ? [] : new byte[contentLength];
        if (contentLength > 0)
        {
            int toCopy = Math.Min(alreadyRead, contentLength);
            Buffer.BlockCopy(all, bodyStart, body, 0, toCopy);
            int offset = toCopy;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
            }
        }

        return new HttpRequestData(method, path, query, headers, body);
    }

    private static Dictionary<string, string> ParseQueryString(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(queryString)) return result;

        foreach (string part in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                result[Uri.UnescapeDataString(part)] = string.Empty;
            }
            else
            {
                string key = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
                string value = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                result[key] = value;
            }
        }
        return result;
    }

    private static int FindHeaderEnd(byte[] buf, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private async Task RouteRequestAsync(Stream stream, HttpRequestData req, CancellationToken ct)
    {
        req.Headers.TryGetValue("Origin", out string? origin);
        string corsHeaders = BuildCorsHeaders(origin);
        string normalizedPath = req.Path.Length > 1 ? req.Path.TrimEnd('/') : req.Path;

        if (req.Method == "OPTIONS")
        {
            await WriteResponseAsync(stream, 204, "No Content", "text/plain", [], corsHeaders, "no-store", isGzip: false, ct).ConfigureAwait(false);
            return;
        }

        if (normalizedPath.StartsWith("/api/mental/", StringComparison.OrdinalIgnoreCase))
        {
            await HandleApiAsync(stream, req, normalizedPath.ToLowerInvariant(), corsHeaders, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method is "GET" or "HEAD")
        {
            bool acceptsGzip = req.Headers.TryGetValue("Accept-Encoding", out var ae) &&
                               ae.Contains("gzip", StringComparison.OrdinalIgnoreCase);
            await ServeStaticAsync(stream, normalizedPath, req.Method == "HEAD", acceptsGzip, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(stream, 404, "Not Found", new { error = "not_found" }, corsHeaders, ct).ConfigureAwait(false);
    }

    private async Task HandleApiAsync(Stream stream, HttpRequestData req, string path, string corsHeaders, CancellationToken ct)
    {
        if (req.Method == "GET" && path == "/api/mental/state")
        {
            if (req.Query.TryGetValue("clientId", out string? clientId) && !string.IsNullOrWhiteSpace(clientId))
            {
                _activeClients[clientId.Trim()] = DateTimeOffset.UtcNow.Ticks;
            }

            _tracker.CheckDespairExpired();
            var snapshot = _tracker.Snapshot;

            if (req.Query.TryGetValue("sinceVersion", out string? sinceStr)
                && long.TryParse(sinceStr, out long sinceVersion)
                && snapshot.Version == sinceVersion)
            {
                await WriteResponseAsync(stream, 204, "No Content", "text/plain", [], corsHeaders, "no-store", isGzip: false, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method != "POST")
        {
            await WriteJsonAsync(stream, 405, "Method Not Allowed", new { error = "method_not_allowed" }, corsHeaders, ct).ConfigureAwait(false);
            return;
        }

        using var doc = ParseJson(req.Body);
        var root = doc?.RootElement ?? default;

        if (path == "/api/mental/bye")
        {
            string? byeClientId = GetString(root, "clientId");
            if (!string.IsNullOrWhiteSpace(byeClientId))
            {
                _activeClients.TryRemove(byeClientId.Trim(), out _);
            }
            ScheduleByeShutdown();
            await WriteJsonAsync(stream, 200, "OK", new { ok = true }, corsHeaders, ct).ConfigureAwait(false);
            return;
        }

        switch (path)
        {
            case "/api/mental/decision":
            {
                string choice = GetString(root, "choice") ?? string.Empty;
                string? note = GetString(root, "note");
                string? clientRequestId = GetString(root, "clientRequestId");
                try
                {
                    var snapshot = _tracker.RecordDecision(choice, note, clientRequestId: clientRequestId);
                    await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new { error = ex.Message }, corsHeaders, ct).ConfigureAwait(false);
                }
                return;
            }

            case "/api/mental/session/start":
            {
                bool openBrowser = GetNullableBool(root, "openBrowser") ?? true;
                string? clientRequestId = GetString(root, "clientRequestId");
                string? previousSessionId = _tracker.CurrentSessionId;
                var (started, error, snapshot) = _tracker.StartTwitterSession(clientRequestId: clientRequestId);
                if (!started)
                {
                    await WriteJsonAsync(stream, 409, "Conflict", new { error = error ?? "cannot_start", state = ToStateDto(snapshot) }, corsHeaders, ct).ConfigureAwait(false);
                    return;
                }

                bool isNewSession = !string.Equals(previousSessionId, snapshot.TwitterSession?.SessionId, StringComparison.Ordinal);
                if (openBrowser && isNewSession && _openTwitterUrl is not null)
                {
                    try { _openTwitterUrl(); }
                    catch (Exception ex) { _log?.LogWarning(ex, "Could not open Twitter/X URL."); }
                }

                await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
                return;
            }

            case "/api/mental/session/pause":
            {
                string reason = GetString(root, "reason") ?? "manual";
                string? sessionId = GetString(root, "sessionId");
                var snapshot = _tracker.PauseTwitterSession(reason, expectedSessionId: sessionId);
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
                return;
            }

            case "/api/mental/session/seen":
            {
                string? sessionId = GetString(root, "sessionId");
                var snapshot = _tracker.MarkTwitterSeen(sessionId: sessionId);
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
                return;
            }

            case "/api/mental/wallet":
            {
                string action = (GetString(root, "action") ?? string.Empty).ToLowerInvariant();
                string? source = GetString(root, "source");
                string? sessionId = GetString(root, "sessionId");
                MentalStateSnapshot snapshot = action switch
                {
                    "consume" => _tracker.ConsumeTwitterSeconds(GetInt(root, "seconds"), source, sessionId),
                    "deduct" => _tracker.DeductTwitterMinutes(GetInt(root, "minutes")),
                    "zero" => _tracker.ZeroWallet(),
                    "window" => _tracker.UpdateWindow(GetString(root, "windowStart") ?? string.Empty, GetString(root, "windowEnd") ?? string.Empty),
                    "seed" => _tracker.SeedIfEmpty(GetInt(root, "seconds"), GetString(root, "windowStart"), GetString(root, "windowEnd")),
                    _ => _tracker.Snapshot,
                };
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(snapshot), corsHeaders, ct).ConfigureAwait(false);
                return;
            }

            case "/api/mental/despair/start":
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(_tracker.StartDespair()), corsHeaders, ct).ConfigureAwait(false);
                return;

            case "/api/mental/despair/complete":
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(_tracker.CompleteDespair()), corsHeaders, ct).ConfigureAwait(false);
                return;

            case "/api/mental/debt/pay":
                await WriteJsonAsync(stream, 200, "OK", ToStateDto(_tracker.MarkDebtPaid(GetString(root, "id") ?? string.Empty)), corsHeaders, ct).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(stream, 404, "Not Found", new { error = "not_found" }, corsHeaders, ct).ConfigureAwait(false);
                return;
        }
    }

    private object ToStateDto(MentalStateSnapshot s)
    {
        bool banned = _tracker.IsTwitterBanned(DateTimeOffset.UtcNow);
        return new
        {
            version = s.Version,
            secondsRemaining = s.SecondsRemaining,
            availableMinutes = s.AvailableMinutes,
            windowStart = s.WindowStart,
            windowEnd = s.WindowEnd,
            brainHistory = s.BrainHistory,
            debts = s.Debts,
            despair = s.Despair,
            lastExtensionReportUtc = s.LastExtensionReportUtc,
            updatedAtUtc = s.UpdatedAtUtc,
            twitterBannedUntilUtc = s.TwitterBannedUntilUtc,
            isTwitterBanned = banned,
            twitterSession = s.TwitterSession ?? TwitterSessionState.Inactive,
        };
    }

    private async Task ServeStaticAsync(Stream stream, string requestPath, bool headOnly, bool acceptsGzip, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_staticRoot) || !Directory.Exists(_staticRoot))
        {
            byte[] msg = Encoding.UTF8.GetBytes("Rotina Blindada build (dist/) não encontrado.");
            await WriteResponseAsync(stream, 503, "Service Unavailable", "text/plain; charset=utf-8", msg, string.Empty, "no-store", false, ct).ConfigureAwait(false);
            return;
        }

        string relative = requestPath == "/" ? "index.html" : requestPath.TrimStart('/');
        string fullRoot = Path.GetFullPath(_staticRoot);
        bool insideRoot = TryResolveUnderRoot(fullRoot, relative, out string candidate);
        bool exists = insideRoot && File.Exists(candidate);

        if (!exists)
        {
            // SPA fallback for client routes (only if no file extension and the request stayed inside the root).
            if (string.IsNullOrEmpty(Path.GetExtension(relative)) && TryResolveUnderRoot(fullRoot, "index.html", out string index))
            {
                candidate = index;
                exists = File.Exists(candidate);
            }
            if (!exists)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), string.Empty, "no-store", false, ct).ConfigureAwait(false);
                return;
            }
        }

        var asset = GetOrLoadAsset(candidate);
        string cacheControl = asset.Immutable ? "public, max-age=31536000, immutable" : "no-cache";
        bool useGzip = acceptsGzip && asset.Gzip.Length > 0 && asset.Gzip.Length < asset.Raw.Length;
        byte[] payload = headOnly ? [] : (useGzip ? asset.Gzip : asset.Raw);
        await WriteResponseAsync(stream, 200, "OK", asset.ContentType, payload, string.Empty, cacheControl, useGzip && !headOnly, ct).ConfigureAwait(false);
    }

    private CachedAsset GetOrLoadAsset(string fullPath) =>
        _assetCache.GetOrAdd(fullPath, path =>
        {
            byte[] raw = File.ReadAllBytes(path);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string contentType = ext switch
            {
                ".html" => "text/html; charset=utf-8",
                ".js" or ".mjs" => "application/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".ico" => "image/x-icon",
                ".woff2" => "font/woff2",
                _ => "application/octet-stream",
            };
            bool immutable = path.Contains($"{Path.DirectorySeparatorChar}assets{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
            bool shouldGzip = raw.Length > 512 && ext is ".html" or ".js" or ".mjs" or ".css" or ".json" or ".svg";
            byte[] gzip = [];
            if (shouldGzip)
            {
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    gz.Write(raw, 0, raw.Length);
                gzip = ms.ToArray();
            }
            return new CachedAsset(raw, gzip, contentType, immutable);
        });

    /// <summary>Resolves a URL path under the static root, refusing absolute paths and traversal outside the root.</summary>
    private static bool TryResolveUnderRoot(string fullRoot, string relative, out string candidate)
    {
        candidate = string.Empty;
        string rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            return candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string BuildCorsHeaders(string? origin)
    {
        var sb = new StringBuilder();
        if (IsAllowedOrigin(origin))
        {
            sb.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\n");
            sb.Append("Vary: Origin\r\n");
        }
        sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Content-Type\r\n");
        return sb.ToString();
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin) || origin == "null") return false;
        if (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) && origin.Length > "chrome-extension://".Length)
            return true;
        if (origin.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) && origin.Length > "edge-extension://".Length)
            return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.Host is "127.0.0.1" or "localhost";
    }

    private static Task WriteJsonAsync(Stream stream, int code, string reason, object payload, string extraHeaders, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", bytes, extraHeaders, "no-store", isGzip: false, ct);
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        string extraHeaders,
        string cacheControl,
        bool isGzip,
        CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        sb.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
        if (isGzip) sb.Append("Content-Encoding: gzip\r\n");
        if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
        sb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static JsonDocument? ParseJson(byte[] body)
    {
        if (body.Length == 0) return null;
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { return null; }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int GetInt(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int value)
            ? value
            : 0;

    private static bool? GetNullableBool(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    public void Dispose()
    {
        bool stopped;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            stopped = StopLocked();
            _certificate?.Dispose();
            _certificate = null;
        }

        if (stopped) RunningChanged?.Invoke(false);
    }
}
