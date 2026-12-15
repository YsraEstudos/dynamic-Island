using Island.Core.Abstractions;

namespace Island.Core.Application;

/// <summary>
/// Production scheduler backed by <see cref="System.Threading.Timer"/>. Each call creates an independent one-shot.
/// Disposing before the callback starts guarantees it never runs. Once the callback has started, disposing
/// does not wait for it, so the coordinator's generation check is what makes late callbacks harmless.
/// Callbacks run on a thread-pool thread, never synchronously inside <see cref="Schedule"/>. An exception that escapes a
/// callback is caught and reported to the error sink: unhandled on a thread-pool thread, it would end the process.
/// </summary>
public sealed class SystemIslandScheduler(Action<Exception>? onCallbackFailed = null) : IIslandScheduler
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public IDisposable Schedule(TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        if (delay > MaxDelay) delay = MaxDelay;
        return new OneShot(delay, callback, onCallbackFailed);
    }

    private sealed class OneShot : IDisposable
    {
        private readonly object _gate = new();
        private readonly Action<Exception>? _onFailed;
        private Action? _callback;
        private Timer? _timer;

        public OneShot(TimeSpan delay, Action callback, Action<Exception>? onFailed)
        {
            _onFailed = onFailed;
            _callback = callback;
            lock (_gate)
            {
                // Created under the lock so Fire, which takes the lock first, always sees a non-null _timer.
                _timer = new Timer(_ => Fire(), null, delay, Timeout.InfiniteTimeSpan);
            }
        }

        private void Fire()
        {
            Action? callback;
            Timer? timer;
            lock (_gate)
            {
                callback = _callback;
                _callback = null;
                timer = _timer;
                _timer = null;
            }

            timer?.Dispose();
            try
            {
                callback?.Invoke();
            }
            catch (Exception ex)
            {
                try { _onFailed?.Invoke(ex); } catch (Exception) { /* Nowhere left to report it. */ }
            }
        }

        public void Dispose()
        {
            Timer? timer;
            lock (_gate)
            {
                _callback = null;
                timer = _timer;
                _timer = null;
            }

            timer?.Dispose();
        }
    }
}
