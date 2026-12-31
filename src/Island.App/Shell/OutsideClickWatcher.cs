using System.Windows.Threading;
using Island.Windows.Input;

namespace Island.App.Shell;

/// <summary>
/// Dispatches physical mouse presses from the independent hook thread to the UI.
/// Hook activation and deactivation run off the UI thread (reusing one message thread inside <see cref="LowLevelMouseWatcher"/>),
/// so opening or closing the island never stalls the first animation frame.
/// </summary>
internal sealed class OutsideClickWatcher : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<int, int, bool> _isInside;
    private readonly Action _onOutsideClick;
    private readonly LowLevelMouseWatcher _watcher;
    private readonly object _syncGate = new();
    private int _generation;
    private volatile bool _active;
    private volatile bool _disposed;
    private bool _syncScheduled;

    public OutsideClickWatcher(Dispatcher dispatcher, Func<int, int, bool> isInside, Action onOutsideClick)
    {
        _dispatcher = dispatcher;
        _isInside = isInside;
        _onOutsideClick = onOutsideClick;
        _watcher = new LowLevelMouseWatcher((x, y) =>
        {
            int generation = Volatile.Read(ref _generation);
            if (!_active || _disposed || _dispatcher.HasShutdownStarted) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (_active && !_disposed && generation == Volatile.Read(ref _generation) && !_isInside(x, y))
                    _onOutsideClick();
            });
        });
    }

    public void Start()
    {
        if (_disposed || _active) return;
        _active = true;
        Interlocked.Increment(ref _generation);
        ScheduleSync();
    }

    public void Stop()
    {
        if (!_active) return;
        _active = false;
        Interlocked.Increment(ref _generation);
        ScheduleSync();
    }

    private void ScheduleSync()
    {
        lock (_syncGate)
        {
            if (_syncScheduled || _disposed) return;
            _syncScheduled = true;
        }
        ThreadPool.QueueUserWorkItem(_ => DrainSync());
    }

    private void DrainSync()
    {
        while (true)
        {
            bool wantActive;
            lock (_syncGate)
            {
                if (_disposed)
                {
                    _syncScheduled = false;
                    return;
                }
                wantActive = _active;
            }

            if (wantActive) _watcher.Start();
            else _watcher.Stop();

            lock (_syncGate)
            {
                if (_disposed || wantActive == _active)
                {
                    _syncScheduled = false;
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_syncGate)
        {
            if (_disposed) return;
            _disposed = true;
            _active = false;
        }
        Interlocked.Increment(ref _generation);
        _watcher.Dispose();
    }
}
