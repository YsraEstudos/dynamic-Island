namespace Island.Core.Pomodoro;

/// <summary>
/// Locks the focus phases of a pomodoro plan so they cannot be paused, reset or re-timed. A session covers the whole
/// plan: distractions are blocked during each focus and through each break, except that Twitter/X and Instagram open
/// in the final minute of a running break, while the timer controls and cycle count stay protected. The next focus
/// locks on Start. An early exit is available only during a locked focus by typing an <see cref="UnlockPhrases"/>
/// phrase. Without a plan, a session lasts for one focus.
/// </summary>
public sealed class AngryPomodoro : IDisposable
{
    /// <summary>How long Twitter/X and Instagram stay open at the end of each running break.</summary>
    public static readonly TimeSpan BreakReleaseWindow = TimeSpan.FromMinutes(1);

    private readonly PomodoroTimer _timer;
    private readonly Func<string> _phrasePicker;

    // Guards the fields below. Timer calls and events happen outside it.
    private readonly object _gate = new();
    private bool _session;
    private bool _locked;
    private bool _scheduledSession;
    private string? _currentPhrase;
    private bool _disposed;

    public AngryPomodoro(PomodoroTimer timer, Func<string>? phrasePicker = null)
    {
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _phrasePicker = phrasePicker ?? (() => UnlockPhrases.Pick());

        _timer.Transitioned += OnTransitioned;
        _timer.Changed += OnChanged;
    }

    /// <summary>True while the distraction lock is active during a focus; false during breaks and manual waits.</summary>
    public bool IsLocked
    {
        get
        {
            lock (_gate) return _locked;
        }
    }

    /// <summary>
    /// True in the final minute of a running break, when Twitter/X and Instagram are released while every other
    /// blocked site, including adult content, stays blocked. A break waiting for Start is not running and opens nothing.
    /// </summary>
    public bool IsBreakReleaseOpen
    {
        get
        {
            lock (_gate)
            {
                if (!_session || _locked || _disposed) return false;
                if (_timer.Phase != PomodoroPhase.Break || !_timer.IsRunning) return false;
                var remaining = _timer.Remaining;
                return remaining > TimeSpan.Zero && remaining <= BreakReleaseWindow;
            }
        }
    }

    /// <summary>True while a session is active, including its free breaks.</summary>
    public bool IsSessionActive
    {
        get
        {
            lock (_gate) return _session;
        }
    }

    /// <summary>The phrase stored for the active session; null when no session is active.</summary>
    public string? CurrentPhrase
    {
        get
        {
            lock (_gate) return _session ? _currentPhrase : null;
        }
    }

    /// <summary>True while the active session was started by the weekly routine, so its block's end ends it.</summary>
    public bool IsScheduledSession
    {
        get
        {
            lock (_gate) return _session && _scheduledSession;
        }
    }

    /// <summary>Raised once for each change of <see cref="IsLocked"/> or <see cref="IsSessionActive"/>. Arbitrary thread, never under the internal lock.</summary>
    public event Action? LockChanged;

    /// <summary>
    /// Starts an angry session, protects its timer controls and locks distractions during the focus phases. A fresh
    /// focus starts a plan of <paramref name="cycles"/> pomodoros; a paused single focus resumes without a plan; a plan
    /// already in progress keeps running. A running single focus keeps its remaining time. The optional lengths apply
    /// to a new plan only.
    /// </summary>
    public void Engage(int cycles, int? focusMinutes = null, int? breakMinutes = null)
        => EngageCore(cycles, sessionName: null, scheduled: false, focusMinutes, breakMinutes);

    /// <summary>Starts an Angry plan owned by the weekly schedule so its time block can end it automatically.</summary>
    public void EngageScheduled(int cycles, string? sessionName, int? focusMinutes = null, int? breakMinutes = null,
        PomodoroPhase initialPhase = PomodoroPhase.Focus, TimeSpan? initialRemaining = null)
        => EngageCore(cycles, sessionName, scheduled: true, focusMinutes, breakMinutes, initialPhase, initialRemaining);

    private void EngageCore(int cycles, string? sessionName, bool scheduled, int? focusMinutes, int? breakMinutes,
        PomodoroPhase initialPhase = PomodoroPhase.Focus, TimeSpan? initialRemaining = null)
    {
        lock (_gate)
        {
            if (_disposed || _session) return;
        }

        if (!_timer.PlanActive)
        {
            if (_timer.Phase != PomodoroPhase.Focus) _timer.SetPhase(PomodoroPhase.Focus);
            if (!_timer.IsRunning && _timer.Remaining == _timer.PhaseDuration)
                _timer.StartPlan(cycles, sessionName, focusMinutes, breakMinutes, initialPhase, initialRemaining);
            else if (!_timer.IsRunning) _timer.Start();
        }
        else if (!_timer.IsRunning)
        {
            _timer.Start();
        }

        var lockNow = _timer.Phase == PomodoroPhase.Focus;
        if (lockNow) _timer.ControlsLocked = true;

        bool engaged;
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            engaged = !disposed && !_session;
            if (engaged)
            {
                _session = true;
                _locked = lockNow;
                _scheduledSession = scheduled;
            }
        }

        // Disposed while we were engaging: Dispose already ran its cleanup, so undo the lock we just set.
        if (disposed)
        {
            _timer.ControlsLocked = false;
            _timer.PlanChangesLocked = false;
            return;
        }

        if (!engaged) return;

        _timer.ControlsLocked = true;
        _timer.PlanChangesLocked = true;
        LockChanged?.Invoke();

        // Focus can end between Start and the flag above. Its handlers ignored us then, so check for it now.
        if (lockNow && _timer.Phase != PomodoroPhase.Focus) Transition(session: _timer.PlanActive, locked: false);
    }

    /// <summary>The active session as it is now, for <see cref="RestoreSession"/> after a restart. Null when no session is active.</summary>
    public AngryResumeState? CaptureSession()
    {
        bool locked;
        bool scheduled;
        string? phrase;
        lock (_gate)
        {
            if (!_session || _disposed) return null;
            locked = _locked;
            scheduled = _scheduledSession;
            phrase = _currentPhrase;
        }

        return new AngryResumeState(_timer.Capture(), locked, phrase, scheduled);
    }

    /// <summary>
    /// Continues a session from <see cref="CaptureSession"/>: the timer resumes from its saved remaining time, and the lock,
    /// phrase and ownership come back as they were. Does nothing when a session is already active or this is disposed.
    /// </summary>
    public void RestoreSession(AngryResumeState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            if (_disposed || _session) return;
        }

        bool locked = state.Locked && state.Timer.Phase == PomodoroPhase.Focus;
        _timer.Restore(state.Timer);
        _timer.ControlsLocked = true;
        _timer.PlanChangesLocked = true;
        lock (_gate)
        {
            if (_disposed) return;
            _session = true;
            _locked = locked;
            _currentPhrase = state.Phrase;
            _scheduledSession = state.Scheduled;
        }

        LockChanged?.Invoke();
    }

    /// <summary>Ends an Angry session only when it belongs to the weekly schedule. Returns false for manual sessions.</summary>
    public bool EndScheduledSession()
    {
        lock (_gate)
        {
            if (!_session || !_scheduledSession || _disposed) return false;
        }

        Transition(session: false, locked: false);
        _timer.Reset();
        return true;
    }

    /// <summary>Picks and stores a fresh phrase for the next unlock attempt. Works whether or not the session is active.</summary>
    public string NewPhrase()
    {
        var phrase = _phrasePicker();
        lock (_gate) _currentPhrase = phrase;
        return phrase;
    }

    /// <summary>
    /// Ends the session when a locked focus is active and <paramref name="typed"/> matches the current phrase, then
    /// resets the timer. A break keeps the Angry session active and cannot be used to unlock it. Always true while no
    /// session is active.
    /// </summary>
    public bool TryUnlock(string? typed)
    {
        string? expected;
        lock (_gate)
        {
            if (!_session) return true;
            if (!_locked || _timer.Phase != PomodoroPhase.Focus) return false;
            expected = _currentPhrase;
        }

        if (expected is null || !UnlockPhrases.IsMatch(expected, typed)) return false;

        lock (_gate)
        {
            if (!_session) return true;
            // The focus may have ended while the user was typing the phrase.
            if (!_locked || _timer.Phase != PomodoroPhase.Focus || !string.Equals(expected, _currentPhrase, StringComparison.Ordinal))
                return false;

            _session = false;
            _locked = false;
            _currentPhrase = null;
            _scheduledSession = false;
        }

        // End the session before the reset: the timer refuses Reset while its controls are locked.
        _timer.ControlsLocked = false;
        _timer.PlanChangesLocked = false;
        LockChanged?.Invoke();
        _timer.Reset();
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer.Transitioned -= OnTransitioned;
        _timer.Changed -= OnChanged;
        Transition(session: false, locked: false);
    }

    // The timer has already switched phase, and started the next one itself when AutoStarted.
    private void OnTransitioned(PomodoroTransition transition)
    {
        bool session;
        lock (_gate) session = _session && !_disposed;
        if (!session) return;

        if (transition.PlanFinished || transition.Ended == PomodoroPhase.Prep || !_timer.PlanActive)
        {
            Transition(session: false, locked: false);
        }
        else if (transition.Next == PomodoroPhase.Focus)
        {
            // A break ended and the next focus started by itself: lock it again.
            Transition(session: true, locked: _timer.IsRunning);
        }
        else
        {
            // A focus ended and the plan carries on into its free break.
            Transition(session: true, locked: false);
        }
    }

    // Covers a Reset during a free break: the plan is gone, so there is nothing left to guard.
    private void OnChanged()
    {
        lock (_gate)
        {
            if (!_session || _locked || _disposed) return;
        }

        if (!_timer.PlanActive) Transition(session: false, locked: false);
        else if (_timer.Phase == PomodoroPhase.Focus && _timer.IsRunning) Transition(session: true, locked: true);
    }

    /// <summary>
    /// Moves to the given state, keeps the timer controls protected for the whole session, and raises
    /// <see cref="LockChanged"/> once when <see cref="IsLocked"/> or <see cref="IsSessionActive"/> changed.
    /// </summary>
    private void Transition(bool session, bool locked)
    {
        bool changed;
        lock (_gate)
        {
            // A timer callback can arrive after a concurrent explicit exit; never resurrect that session.
            if (session && !_session) return;

            changed = _session != session || _locked != locked;
            _session = session;
            _locked = locked;
            if (!session)
            {
                _currentPhrase = null;
                _scheduledSession = false;
            }
        }

        _timer.ControlsLocked = session;
        _timer.PlanChangesLocked = session;
        if (changed) LockChanged?.Invoke();
    }
}
