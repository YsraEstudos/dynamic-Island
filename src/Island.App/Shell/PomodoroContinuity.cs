using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Island.App.Widgets;
using Island.Core.Configuration;
using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.App.Shell;

/// <summary>Safely keeps normal sessions and pauses them when Windows reports inactivity or suspension.</summary>
internal sealed class PomodoroContinuity : IDisposable
{
    private readonly PomodoroTimer _timer;
    private readonly AngryPomodoro _angry;
    private readonly Func<IslandSettings> _settings;
    private readonly PomodoroNormalSessionStore _store;
    private readonly Action<string> _notice;
    private readonly DispatcherTimer _poll;
    private readonly UiSignal _stateChanged;
    private PomodoroTimerState? _lastObserved;
    private PomodoroTimerState? _lastSaved;
    private PomodoroTimerState? _lastRequested;
    private bool _started;
    private bool _disposed;
    private bool _suspended;
    private bool _ownsSnapshot;
    private bool _saveErrorReported;

    // Background checkpoint writer: one drain at a time, newest pending snapshot wins (stale ones coalesce),
    // and a final synchronous flush waits for the in-flight write so the last state always lands on disk last.
    private readonly object _saveLock = new();
    private SaveOperation? _pendingSave;
    private bool _drainActive;
    internal Func<TimeSpan> IdleTimeProvider { get; set; } = IdleTime;

    public PomodoroContinuity(PomodoroTimer timer, AngryPomodoro angry, Func<IslandSettings> settings,
        PomodoroNormalSessionStore store, Action<string> notice)
    {
        _timer = timer; _angry = angry; _settings = settings; _store = store; _notice = notice;
        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _poll.Tick += OnPoll;
        _stateChanged = new UiSignal(_poll.Dispatcher, RefreshCheckpoints);
    }

    public void Start(Window owner)
    {
        if (_started || _disposed) return;
        _started = true;
        if (!_angry.IsSessionActive && _store.Load() is { } state)
        {
            _ownsSnapshot = true;
            if (System.Windows.MessageBox.Show(owner, "Deseja recuperar a sessão de foco anterior? Ela será retomada pausada.",
                "Recuperar Pomodoro", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _lastSaved = state;
                _timer.Restore(state with { Running = false });
            }
            else { _store.Clear(); _ownsSnapshot = false; }
        }

        _timer.Changed += OnNormalTimerChanged;
        _angry.LockChanged += _stateChanged.Signal;
        RefreshCheckpoints();
    }

    public void Suspend()
    {
        _suspended = PauseFocus();
        Save(_timer.Capture(), flush: true);
    }

    public void Resume()
    {
        if (_suspended) _notice("Foco pausado durante a suspensão. Clique em iniciar para continuar.");
        _suspended = false;
    }

    public void Lock() { if (PauseFocus()) _notice("Foco pausado enquanto a tela está bloqueada."); }

    private void OnNormalTimerChanged()
    {
        if (!_angry.IsSessionActive) _stateChanged.Signal();
    }

    private void RefreshCheckpoints()
    {
        if (_angry.IsSessionActive)
        {
            _lastObserved = null;
            _poll.Stop();
            return;
        }

        PomodoroTimerState state = _timer.Capture();
        // A running timer raises Changed every second. Only a structural change requires a save here.
        // The periodic checkpoint keeps the recovery window for elapsed time during a running phase.
        if (!state.Running || _lastObserved is not { } previous || (previous with { Remaining = state.Remaining }) != state)
            Save(state, flush: false);
        _lastObserved = state;
        UpdatePoll(state);
    }

    private void OnPoll(object? sender, EventArgs e)
    {
        var settings = _settings();
        if (settings.PomodoroIdlePauseEnabled && CanPauseFocus()
            && IdleTimeProvider() >= TimeSpan.FromMinutes(Math.Clamp(settings.PomodoroIdleMinutes, 1, 120))
            && PauseFocus()) _notice("Foco pausado por inatividade. Clique em iniciar para continuar.");

        PomodoroTimerState state = _timer.Capture();
        Save(state, flush: false);
        UpdatePoll(state);
    }

    private void UpdatePoll(PomodoroTimerState state)
    {
        bool needed = _started && !_angry.IsSessionActive && (state.Running || _saveErrorReported);
        if (_poll.IsEnabled != needed) _poll.IsEnabled = needed;
    }

    private bool CanPauseFocus() =>
        !_angry.IsSessionActive && _timer.IsRunning && _timer.Phase is PomodoroPhase.Focus or PomodoroPhase.FreeFocus;

    private bool PauseFocus()
    {
        if (!CanPauseFocus()) return false;
        _timer.Pause();
        return true;
    }

    private void Save(PomodoroTimerState state, bool flush)
    {
        if (_angry.IsSessionActive) return;
        if (ShouldPersist(state))
        {
            if (!flush && (state == _lastRequested || state == _lastSaved))
            {
                _saveErrorReported = false;
                return;
            }

            _lastRequested = state;
            _ownsSnapshot = true;
            var operation = SaveOperation.Save(state);
            if (flush) Flush(operation);
            else Enqueue(operation);
            return;
        }

        bool hadSnapshot = _ownsSnapshot || _lastRequested is not null;
        _ownsSnapshot = false;
        _lastSaved = null;
        _lastRequested = null;
        _saveErrorReported = false;
        if (hadSnapshot)
        {
            var operation = SaveOperation.Clear();
            if (flush) Flush(operation);
            else Enqueue(operation);
        }
    }

    private static bool ShouldPersist(PomodoroTimerState state) =>
        state.Running || state.PlanTotal > 0 || state.AwaitingNextPhase
        || state.Phase == PomodoroPhase.FreeFocus || state.Remaining < state.PhaseDuration;

    private enum SaveKind
    {
        Save,
        Clear,
    }

    private readonly record struct SaveOperation(SaveKind Kind, PomodoroTimerState? State)
    {
        public static SaveOperation Save(PomodoroTimerState state) => new(SaveKind.Save, state);
        public static SaveOperation Clear() => new(SaveKind.Clear, null);
    }

    /// <summary>Queues a write on the thread pool. A newer operation replaces any pending older one.</summary>
    private void Enqueue(SaveOperation operation)
    {
        bool startWorker;
        lock (_saveLock)
        {
            _pendingSave = operation;
            startWorker = !_drainActive;
            if (startWorker) _drainActive = true;
        }
        if (startWorker) _ = Task.Run(Drain);
    }

    /// <summary>Final synchronous flush (suspend/dispose): waits for any in-flight write, then writes the final state last.</summary>
    private void Flush(SaveOperation operation)
    {
        lock (_saveLock)
        {
            _pendingSave = operation;
            if (_drainActive)
            {
                while (_drainActive) Monitor.Wait(_saveLock);
                return;
            }
            _drainActive = true;
        }
        Drain();
    }

    private void Drain()
    {
        while (true)
        {
            SaveOperation operation;
            lock (_saveLock)
            {
                if (_pendingSave is not { } pending)
                {
                    _drainActive = false;
                    Monitor.PulseAll(_saveLock);
                    return;
                }
                operation = pending;
                _pendingSave = null;
            }

            bool saved;
            try
            {
                if (operation.Kind == SaveKind.Clear)
                {
                    _store.Clear();
                    saved = true;
                }
                else
                {
                    saved = _store.Save(operation.State!);
                }
            }
            catch (Exception)
            {
                saved = false;
            }

            if (operation.Kind == SaveKind.Save) ReportSaveResult(operation.State!, saved);
        }
    }

    private void ReportSaveResult(PomodoroTimerState state, bool saved)
    {
        Dispatcher dispatcher = _poll.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        try
        {
            dispatcher.BeginInvoke(new Action(() => OnSaveResult(state, saved)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException) { }
    }

    private void OnSaveResult(PomodoroTimerState state, bool saved)
    {
        if (saved)
        {
            _lastSaved = state;
            _ownsSnapshot = true;
            _saveErrorReported = false;
            if (_started && !_disposed && !_angry.IsSessionActive) UpdatePoll(_timer.Capture());
            return;
        }

        _lastRequested = null;   // allow the next checkpoint to retry
        if (_disposed) return;
        if (!_saveErrorReported)
        {
            _saveErrorReported = true;
            _notice("Não foi possível salvar a sessão para recuperação.");
        }
        if (_started && !_angry.IsSessionActive) UpdatePoll(_timer.Capture());
    }

    /// <summary>Test hook: waits until every queued checkpoint write has finished.</summary>
    internal bool WaitForPendingSaves(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        lock (_saveLock)
        {
            while (_drainActive)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !Monitor.Wait(_saveLock, remaining)) return false;
            }
            return _pendingSave is null;
        }
    }

    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Tick)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Tick; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Changed -= OnNormalTimerChanged;
        _angry.LockChanged -= _stateChanged.Signal;
        _stateChanged.Dispose();
        _poll.Stop();
        Save(_timer.Capture(), flush: true);
    }
}
