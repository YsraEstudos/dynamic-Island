using Microsoft.Extensions.Logging;

namespace Island.Windows.Focus;

/// <summary>One accessibility read at a time, off the UI thread; newer requests replace pending ones.</summary>
internal sealed class BrowserTitleReader(Func<IntPtr, string?> read, Action<IntPtr, string?> deliver,
    ILogger? logger = null, TimeSpan? readTimeout = null)
{
    private static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(2);

    private sealed class Request(IntPtr window, SynchronizationContext? context, long version)
    {
        public IntPtr Window { get; } = window;
        public SynchronizationContext? Context { get; } = context;
        public long Version { get; } = version;
        public volatile bool Abandoned;
    }

    private readonly object _gate = new();
    private readonly TimeSpan _readTimeout = readTimeout is { } timeout && timeout > TimeSpan.Zero
        ? timeout
        : DefaultReadTimeout;
    private Request? _pending;
    private long _version;
    private bool _reading;

    public void Queue(IntPtr hwnd, SynchronizationContext? context)
    {
        lock (_gate)
        {
            _pending = new Request(hwnd, context, ++_version);
            if (_reading) return;
            _reading = true;
        }
        _ = Task.Run(ReadPending);
    }

    public void Cancel()
    {
        lock (_gate)
        {
            ++_version;
            _pending = null;
        }
    }

    private void ReadPending()
    {
        while (true)
        {
            Request request;
            lock (_gate)
            {
                if (_pending is null)
                {
                    _reading = false;
                    return;
                }
                request = _pending;
                _pending = null;
            }

            string? title = ReadWithTimeout(request);

            void Deliver()
            {
                if (request.Abandoned) return;
                lock (_gate)
                {
                    if (request.Version != _version) return;
                }
                // Do not hold the queue lock while calling back into the guard.
                deliver(request.Window, title);
            }

            try
            {
                if (request.Context is null) Deliver();
                else request.Context.Post(_ => Deliver(), null);
            }
            catch (Exception ex) { logger?.LogDebug(ex, "Browser title result could not be delivered."); }
        }
    }

    private string? ReadWithTimeout(Request request)
    {
        try
        {
            // LongRunning uses a dedicated thread instead of the shared pool: a stuck accessibility read must not
            // starve the pool (and delay the fresh read that follows the timeout).
            Task<string?> readTask = Task.Factory.StartNew(() => read(request.Window), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!readTask.Wait(_readTimeout))
            {
                // The accessibility provider is stuck. Abandon this generation so a later request can run on a
                // fresh worker instead of waiting forever behind this one; a late result is dropped.
                request.Abandoned = true;
                logger?.LogDebug("Browser accessibility title read timed out after {Timeout} ms; abandoning it.", _readTimeout.TotalMilliseconds);
                return null;
            }
            return readTask.Result;
        }
        catch (Exception ex)
        {
            Exception cause = ex is AggregateException { InnerException: { } inner } ? inner : ex;
            logger?.LogDebug(cause, "Browser accessibility title read failed.");
            return null;
        }
    }
}
