using System.Windows.Threading;
using Island.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Island.App.Shell;

/// <summary>
/// Re-evaluates fullscreen after display changes, resume and unlock, coalescing rapid notifications with a
/// debounce on the UI dispatcher. The evaluation result is handed to the apply callback, which re-asserts the
/// overlay/position only when the coordinator's Suspended state does not hide the island.
/// </summary>
public sealed class FullscreenRecheckScheduler : IDisposable
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(300);

    private readonly Func<bool> _evaluate;
    private readonly Action<bool> _apply;
    private readonly IFullscreenRecheckTimer _timer;
    private readonly ILogger? _log;
    private readonly object _gate = new();
    private int _generation;
    private bool _disposed;

    public FullscreenRecheckScheduler(IDisplayService display, Action<bool> apply, Dispatcher dispatcher, ILogger? log = null)
        : this(
            (display ?? throw new ArgumentNullException(nameof(display))).Evaluate,
            apply ?? throw new ArgumentNullException(nameof(apply)),
            new DispatcherFullscreenRecheckTimer(dispatcher ?? throw new ArgumentNullException(nameof(dispatcher))),
            log)
    {
    }

    /// <summary>Test seam: lets a test supply the timer without a WPF dispatcher or real fullscreen detection.</summary>
    internal FullscreenRecheckScheduler(Func<bool> evaluate, Action<bool> apply, IFullscreenRecheckTimer timer, ILogger? log = null)
    {
        _evaluate = evaluate ?? throw new ArgumentNullException(nameof(evaluate));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _log = log;
    }

    /// <summary>Requests a debounced re-evaluation. Safe to call from any thread.</summary>
    public void Schedule()
    {
        int generation;
        lock (_gate)
        {
            if (_disposed) return;
            generation = ++_generation;
        }

        try
        {
            _timer.Schedule(DefaultDelay, () => Run(generation));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not schedule the fullscreen re-evaluation");
        }
    }

    private void Run(int generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            _generation++;
        }

        try
        {
            bool isFullscreen = _evaluate();
            _apply(isFullscreen);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Fullscreen re-evaluation failed");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
        }
        _timer.Dispose();
    }
}

internal interface IFullscreenRecheckTimer : IDisposable
{
    void Schedule(TimeSpan delay, Action callback);
}

/// <summary>Production timer: one DispatcherTimer restarted on every request so bursts collapse into the last one.</summary>
internal sealed class DispatcherFullscreenRecheckTimer : IFullscreenRecheckTimer
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly object _gate = new();
    private Action? _callback;
    private bool _disposed;

    public DispatcherFullscreenRecheckTimer(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
        _timer.Tick += (_, _) =>
        {
            Action? callback;
            lock (_gate)
            {
                callback = _callback;
                _callback = null;
            }
            _timer.Stop();
            callback?.Invoke();
        };
    }

    public void Schedule(TimeSpan delay, Action callback)
    {
        if (_dispatcher.CheckAccess()) Arm(delay, callback);
        else _dispatcher.BeginInvoke(new Action(() => Arm(delay, callback)));
    }

    private void Arm(TimeSpan delay, Action callback)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _callback = callback;
        }
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _callback = null;
        }
        if (_dispatcher.CheckAccess()) _timer.Stop();
        else _dispatcher.BeginInvoke(new Action(() => _timer.Stop()));
    }
}
