using System.Net.Http.Headers;
using System.Diagnostics;
using Island.Core.Phone;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Phone;

/// <summary>
/// Subscribes to the phone's token-sync topic and hands every FCM token the app publishes to the island.
/// The topic depends only on the Firebase project id (<see cref="PhoneTokenSync.TopicFor"/>), never on the
/// token itself, so a reinstalled app — which always gets a brand-new token — fixes the island by itself
/// instead of waiting for someone to paste the token into the settings.
/// <para>
/// Streaming only, like the ack listener: one long GET (<c>/json?since=…</c>, <c>ResponseHeadersRead</c>) with one
/// JSON document per line, reconnecting after a short delay. The first connection looks back far enough to catch
/// a token published while the island was closed; later reconnects only look at the last few seconds.
/// Every failure is logged and never thrown at the app.
/// </para>
/// </summary>
public sealed class PhoneTokenSyncListener : IDisposable
{
    public const string BaseUrl = "https://ntfy.sh";

    /// <summary>Maximum delay after repeated token-sync connection failures while running in the background.</summary>
    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan StableConnectionDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The phone publishes once per app launch and ntfy keeps messages for hours, so the first connection must
    /// look back far enough to catch a token published while the island was not running.
    /// </summary>
    public static readonly TimeSpan InitialLookback = TimeSpan.FromHours(12);

    /// <summary>Overlap used after a reconnect, so a token published during the gap is not missed.</summary>
    private static readonly TimeSpan SinceOverlap = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger? _log;
    private readonly Func<double> _jitterSource;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string? _topic;
    private readonly object _gate = new();
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private bool _disposed;
    private bool _firstConnect = true;
    private DateTimeOffset? _lastAcceptedTimestamp;

    /// <param name="projectId">Firebase project id read from the FCM service account; a blank value disables the listener.</param>
    public PhoneTokenSyncListener(HttpClient http, string projectId, Func<DateTimeOffset>? clock = null, ILogger? log = null,
        Func<double>? jitterSource = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _jitterSource = jitterSource ?? Random.Shared.NextDouble;
        _delay = delay ?? Task.Delay;
        _topic = string.IsNullOrWhiteSpace(projectId) ? null : PhoneTokenSync.TopicFor(projectId);
    }

    /// <summary>
    /// Client for the long-lived stream: no request timeout (the stream stays open) and a short connect timeout so a
    /// broken network is retried quickly. The caller owns the returned client.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Raised for every token received, on a background thread. Handler exceptions are logged.</summary>
    public event Action<string>? TokenReceived;

    /// <summary>True when a project id was supplied and there is a topic to stream.</summary>
    public bool IsConfigured => _topic is not null;

    /// <summary>Starts streaming the token-sync topic. Idempotent.</summary>
    public void Start()
    {
        string? topic = _topic;
        if (topic is null) return;

        lock (_gate)
        {
            if (_disposed || _streamTask is not null) return;
            var cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamTask = Task.Run(() => StreamAsync(topic, cts.Token));
        }
    }

    /// <summary>Stops the stream. Idempotent.</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? stream;
        lock (_gate)
        {
            cts = _streamCts;
            stream = _streamTask;
            _streamCts = null;
            _streamTask = null;
        }

        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (stream is null) cts?.Dispose();
        else _ = stream.ContinueWith(_ => cts!.Dispose(), TaskScheduler.Default);
    }

    private async Task StreamAsync(string topic, CancellationToken ct)
    {
        int failureAttempt = 0;
        while (!ct.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            bool successfulResponse = false;
            try
            {
                TimeSpan lookback = IsFirstConnect() ? InitialLookback : SinceOverlap;
                long since = _clock().ToUnixTimeSeconds() - (long)lookback.TotalSeconds;
                string url = $"{BaseUrl}/{Uri.EscapeDataString(topic)}/json?since={since}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));

                using HttpResponseMessage response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _log?.LogWarning("ntfy answered {Status}; retrying the token-sync stream", (int)response.StatusCode);
                }
                else
                {
                    successfulResponse = true;
                    await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);
                    while (!ct.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (line is null) break; // server closed the stream: reconnect
                        HandleLine(line);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
            {
                _log?.LogWarning("Phone token-sync stream failed ({Message}); retrying", ex.Message);
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Phone token-sync stream failed unexpectedly; retrying");
            }

            if (successfulResponse && Stopwatch.GetElapsedTime(started) >= StableConnectionDuration)
            {
                failureAttempt = 0;
                MarkFirstConnectDone();
            }

            try
            {
                TimeSpan delay = PhoneStreamRetryBackoff.GetDelay(failureAttempt++, MaxReconnectDelay, _jitterSource());
                await _delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private bool IsFirstConnect()
    {
        lock (_gate) return _firstConnect;
    }

    private void MarkFirstConnectDone()
    {
        lock (_gate) _firstConnect = false;
    }

    private void HandleLine(string line)
    {
        if (!PhoneTokenSync.TryParseNtfyLine(line, out string? token, out DateTimeOffset? timestamp)) return;
        lock (_gate)
        {
            // Ignore replayed older messages so they cannot overwrite a newer synced token.
            if (timestamp is { } ts)
            {
                if (_lastAcceptedTimestamp is { } previous && ts < previous) return;
                _lastAcceptedTimestamp = ts;
            }
            _firstConnect = false;
        }

        try
        {
            TokenReceived?.Invoke(token);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Phone token-sync handler threw");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
