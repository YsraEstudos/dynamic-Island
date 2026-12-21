using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Configuration;

namespace Island.Core.Pomodoro;

public enum PomodoroPhase { Focus, Break, Prep, FreeFocus }

/// <summary>
/// Focus/break countdown, configurable preparation, and an optional free-focus stopwatch.
/// One scheduler timer is live only while running; it is re-armed after every tick so that
/// ticks land on whole-second boundaries of the remaining time. Remaining time is derived from the clock
/// (start instant plus remaining-at-start), so it never drifts with timer jitter. Thread-safe.
/// A plan (<see cref="StartPlan"/>) runs a number of focus/break pairs back to back: each natural phase end starts
/// the next phase automatically or waits for Start, according to the plan's captured preference. The last break ends
/// the plan. Without a plan a phase end just pauses on the next phase.
/// </summary>
public sealed class PomodoroTimer : IDisposable
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 120;
    public const int MinCycles = 1;
    public const int MaxCycles = 24;
    /// <summary>Default length of the Pré phase, retained for compatibility.</summary>
    public const int PrepMinutes = 5;
    /// <summary>Focus and break lengths used when a scheduled start does not name its own.</summary>
    public const int DefaultFocusMinutes = 25;
    public const int DefaultBreakMinutes = 5;

    private readonly IIslandScheduler _scheduler;
    private readonly Func<IslandSettings> _settings;
    private readonly Func<DateTimeOffset> _clock;

    // Guards all fields below. Events are raised after the lock is released.
    private readonly object _gate = new();
    private PomodoroPhase _phase = PomodoroPhase.Focus;
    private TimeSpan _phaseDuration;
    // Remaining time when last paused or reset; while running, the countdown is measured from _startedAt.
    private TimeSpan _remainingAtStart;
    private DateTimeOffset _startedAt;
    private bool _running;
    private bool _controlsLocked;
    private bool _planChangesLocked;
    // Pomodoros in the active plan (0 = no plan) and the 1-based pomodoro currently running in it.
    private int _planTotal;
    private int _planCycle;
    private IDisposable? _tick;
    // Bumped whenever the live timer is cancelled or replaced, so a callback that was already dispatched does nothing.
    private int _generation;
    private bool _disposed;
    private bool _autoAdvance = true;
    private bool _awaitingNextPhase;
    private bool _prepareNotified;
    private string _sessionGoal = string.Empty;
    private TimeSpan _planFocusDuration, _planBreakDuration;
    private int _longBreakEvery;
    private TimeSpan _longBreakDuration;
    private string _freeFocusId = string.Empty, _freeFocusProfileId = string.Empty;

    public string SessionGoal { get { lock (_gate) return _sessionGoal; } }
    public string FreeFocusId { get { lock (_gate) return _freeFocusId; } }
    public string FreeFocusProfileId { get { lock (_gate) return _freeFocusProfileId; } }
    public bool IsAwaitingNextPhase { get { lock (_gate) return _awaitingNextPhase; } }
    public bool AutoAdvance { get { lock (_gate) { if (_planTotal > 0) return _autoAdvance; } return _settings().PomodoroAutoAdvance; } }
    public bool IsPreparingForBreak
    {
        get
        {
            lock (_gate)
            {
                var remaining = RemainingLocked(_clock());
                return _running && _phase == PomodoroPhase.Focus && remaining > TimeSpan.Zero && remaining <= TimeSpan.FromSeconds(30);
            }
        }
    }
    /// <summary>Raised once per focus when its running countdown enters the final 30 seconds.</summary>
    public event Action? BreakApproaching;

    public PomodoroTimer(IIslandScheduler scheduler, Func<IslandSettings> settings, Func<DateTimeOffset>? clock = null)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clock = clock ?? MonotonicNow;

        _phaseDuration = FocusDuration(_settings());
        _remainingAtStart = _phaseDuration;
    }

    /// <summary>
    /// The default clock: time since boot, which keeps counting through sleep but ignores changes to the system clock.
    /// The countdown only ever subtracts two readings, so a wall clock moved forward could otherwise end a locked
    /// (Angry) focus at once. Only differences of its values are meaningful.
    /// </summary>
    private static DateTimeOffset MonotonicNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Environment.TickCount64);

    public PomodoroPhase Phase
    {
        get
        {
            lock (_gate) return _phase;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _running;
        }
    }

    public TimeSpan Remaining
    {
        get
        {
            lock (_gate) return RemainingLocked(_clock());
        }
    }

    public TimeSpan PhaseDuration
    {
        get
        {
            lock (_gate) return _phaseDuration;
        }
    }

    /// <summary>The break length of the active plan, as captured when it started. Only meaningful while a plan is active.</summary>
    public TimeSpan PlanBreakDuration
    {
        get
        {
            lock (_gate) return BreakForCycleLocked(_planCycle);
        }
    }

    /// <summary>True while a plan is active, including while it is paused.</summary>
    public bool PlanActive
    {
        get
        {
            lock (_gate) return _planTotal > 0;
        }
    }

    /// <summary>1-based pomodoro of the active plan; 0 when no plan is active.</summary>
    public int Cycle
    {
        get
        {
            lock (_gate) return _planCycle;
        }
    }

    /// <summary>Pomodoros in the active plan; 0 when no plan is active.</summary>
    public int TotalCycles
    {
        get
        {
            lock (_gate) return _planTotal;
        }
    }

    /// <summary>When true, Pause, Reset, SetPhase and SetMinutes are silent no-ops; Start and natural completion still work.</summary>
    public bool ControlsLocked
    {
        get
        {
            lock (_gate) return _controlsLocked;
        }
        set
        {
            lock (_gate) _controlsLocked = value;
        }
    }

    /// <summary>When true, the total cycle count cannot be changed for the active plan.</summary>
    public bool PlanChangesLocked
    {
        get
        {
            lock (_gate) return _planChangesLocked;
        }
        set
        {
            lock (_gate) _planChangesLocked = value;
        }
    }

    /// <summary>Raised on every tick (about once per second while running) and after every control call. Arbitrary thread.</summary>
    public event Action? Changed;

    /// <summary>Raised once when the remaining time reaches zero; argument is the phase that just ended. The timer then switches to the other phase, paused unless a plan carries on.</summary>
    public event Action<PomodoroPhase>? PhaseCompleted;

    /// <summary>Raised after <see cref="PhaseCompleted"/> on every natural phase end, with or without a plan. Arbitrary thread.</summary>
    public event Action<PomodoroTransition>? Transitioned;

    /// <summary>
    /// A subscriber of one of this timer's events threw. The timer keeps going and the other subscribers still run:
    /// the countdown fires on a thread-pool timer, where an escaping exception would end the process.
    /// </summary>
    public event Action<Exception>? ListenerFailed;

    /// <summary>Starts counting down. No-op while already running.</summary>
    public void Start()
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed) return;
            if (!_running)
            {
                if (_planTotal == 0 && _remainingAtStart == _phaseDuration && !_awaitingNextPhase)
                    _sessionGoal = PomodoroProfiles.CleanText(settings.PomodoroGoal, 160);
                _awaitingNextPhase = false;
                _running = true;
                _startedAt = _clock();
                ArmLocked(_phase == PomodoroPhase.FreeFocus ? TimeSpan.FromSeconds(1) : DelayFor(_remainingAtStart));
            }
        }

        RaiseChanged();
    }

    /// <summary>
    /// Starts a plan of <paramref name="cycles"/> focus/break pairs (clamped to <see cref="MinCycles"/>..<see cref="MaxCycles"/>).
    /// <paramref name="focusMinutes"/> and <paramref name="breakMinutes"/> fix the phase lengths of this plan; left null they
    /// come from the settings, and later changes to the settings do not touch a plan already running.
    /// A fresh focus starts counting at once; later phases follow the captured auto/manual preference. No-op while controls are locked.
    /// </summary>
    public void StartPlan(int cycles, string? sessionName = null, int? focusMinutes = null, int? breakMinutes = null,
        PomodoroPhase initialPhase = PomodoroPhase.Focus, TimeSpan? initialRemaining = null)
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked) return;
            StopLocked();
            _planFocusDuration = focusMinutes is { } focus ? PhaseMinutes(focus) : FocusDuration(settings);
            _planBreakDuration = breakMinutes is { } brk ? PhaseMinutes(brk) : BreakDuration(settings);
            _longBreakEvery = settings.PomodoroLongBreakEnabled ? Math.Clamp(settings.PomodoroLongBreakEvery, 1, MaxCycles) : 0;
            _longBreakDuration = PhaseMinutes(settings.PomodoroLongBreakMinutes);
            _phase = initialPhase == PomodoroPhase.Break ? PomodoroPhase.Break : PomodoroPhase.Focus;
            _planTotal = Math.Clamp(cycles, MinCycles, MaxCycles);
            _planCycle = 1;
            _phaseDuration = _phase == PomodoroPhase.Break ? BreakForCycleLocked(_planCycle) : _planFocusDuration;
            _remainingAtStart = initialRemaining is { } rem && rem > TimeSpan.Zero && rem < _phaseDuration
                ? rem
                : _phaseDuration;
            _autoAdvance = settings.PomodoroAutoAdvance;
            _sessionGoal = PomodoroProfiles.CleanText(sessionName ?? settings.PomodoroGoal, 160);
            _awaitingNextPhase = false;
            _prepareNotified = false;
            _running = true;
            _startedAt = _clock();
            ArmLocked(DelayFor(_remainingAtStart));
        }

        RaiseChanged();
    }

    /// <summary>Start an untimed focus that counts up without scheduled breaks.</summary>
    public void StartFreeFocus()
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked || _planTotal > 0 || _running) return;
            StopLocked();
            _phase = PomodoroPhase.FreeFocus;
            _phaseDuration = TimeSpan.Zero;
            _remainingAtStart = TimeSpan.Zero;
            _sessionGoal = PomodoroProfiles.CleanText(settings.PomodoroGoal, 160);
            _freeFocusId = Guid.NewGuid().ToString("N");
            _freeFocusProfileId = settings.PomodoroProfileId;
            _awaitingNextPhase = false;
            _running = true;
            _startedAt = _clock();
            ArmLocked(TimeSpan.FromSeconds(1));
        }
        RaiseChanged();
    }

    /// <summary>
    /// Re-aligns an already-running plan to a clock boundary (used by <see cref="PomodoroWeeklySchedule"/> when
    /// resuming or reconciling a scheduled session that drifted off its grid). Preserves the Angry lock and session goal.
    /// </summary>
    public void RealignPlan(int remainingCycles, PomodoroPhase phase, TimeSpan remaining)
    {
        lock (_gate)
        {
            if (_disposed || _planTotal == 0) return;
            _phase = phase == PomodoroPhase.Break ? PomodoroPhase.Break : PomodoroPhase.Focus;
            _planTotal = Math.Clamp(remainingCycles, MinCycles, MaxCycles);
            _planCycle = 1;
            _phaseDuration = _phase == PomodoroPhase.Break ? BreakForCycleLocked(_planCycle) : _planFocusDuration;
            _remainingAtStart = remaining > TimeSpan.Zero && remaining < _phaseDuration
                ? remaining
                : _phaseDuration;
            _awaitingNextPhase = false;
            _prepareNotified = false;
            if (_running)
            {
                _startedAt = _clock();
                ArmLocked(DelayFor(_remainingAtStart));
            }
        }

        RaiseChanged();
    }

    /// <summary>The timer's state at this instant, for <see cref="Restore"/> after a restart.</summary>
    public PomodoroTimerState Capture()
    {
        lock (_gate)
        {
            return new PomodoroTimerState(_phase, _phaseDuration, RemainingLocked(_clock()), _running, _planTotal, _planCycle,
                _planFocusDuration, _planBreakDuration, _autoAdvance, _sessionGoal, _awaitingNextPhase, _longBreakEvery, _longBreakDuration, _freeFocusId, _freeFocusProfileId, _prepareNotified);
        }
    }

    /// <summary>
    /// Puts back a state from <see cref="Capture"/>. A running state counts down again from its saved remaining time.
    /// Impossible values (negative remaining, cycle beyond the plan, invalid durations) are normalized first, so a
    /// corrupted file cannot complete a phase at once or lock the controls in an impossible plan.
    /// The controls lock is left alone: the Angry session restores its own. Does nothing on a disposed timer.
    /// </summary>
    public void Restore(PomodoroTimerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            if (_disposed) return;
            StopLocked();
            PomodoroTimerState normalized = NormalizeState(state, _settings());
            _phase = normalized.Phase;
            _phaseDuration = normalized.PhaseDuration;
            _remainingAtStart = normalized.Remaining;
            _planTotal = normalized.PlanTotal;
            _planCycle = normalized.PlanCycle;
            _planFocusDuration = normalized.PlanFocusDuration;
            _planBreakDuration = normalized.PlanBreakDuration;
            _longBreakEvery = normalized.LongBreakEvery;
            _longBreakDuration = normalized.LongBreakDuration;
            _freeFocusId = string.IsNullOrEmpty(normalized.FreeFocusId) && normalized.Phase == PomodoroPhase.FreeFocus ? Guid.NewGuid().ToString("N") : normalized.FreeFocusId;
            _freeFocusProfileId = string.IsNullOrEmpty(normalized.FreeFocusProfileId) ? _settings().PomodoroProfileId : normalized.FreeFocusProfileId;
            _autoAdvance = normalized.AutoAdvance;
            _sessionGoal = normalized.SessionGoal;
            _awaitingNextPhase = normalized.AwaitingNextPhase;
            _prepareNotified = normalized.PrepareNotified;
            if (normalized.Running)
            {
                _running = true;
                _startedAt = _clock();
                ArmLocked(_phase == PomodoroPhase.FreeFocus ? TimeSpan.FromSeconds(1) : DelayFor(_remainingAtStart));
            }
        }

        RaiseChanged();
    }

    private static readonly TimeSpan MaxRestorableDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaxRestorableFreeFocus = TimeSpan.FromDays(365);

    /// <summary>
    /// Repairs a restored state so it passes <see cref="PomodoroTimerState.IsConsistent"/>. A negative remaining time
    /// restarts the phase instead of completing it at once; a cycle beyond the plan is clamped; invalid durations fall
    /// back to the settings.
    /// </summary>
    private static PomodoroTimerState NormalizeState(PomodoroTimerState state, IslandSettings settings)
    {
        PomodoroPhase phase = Enum.IsDefined(state.Phase) ? state.Phase : PomodoroPhase.Focus;
        TimeSpan planFocus = RestorableDuration(state.PlanFocusDuration, FocusDuration(settings));
        TimeSpan planBreak = RestorableDuration(state.PlanBreakDuration, BreakDuration(settings));
        int longBreakEvery = Math.Clamp(state.LongBreakEvery, 0, MaxCycles);
        TimeSpan longBreak = RestorableDuration(state.LongBreakDuration, PhaseMinutes(settings.PomodoroLongBreakMinutes));
        string sessionGoal = state.SessionGoal ?? string.Empty;
        string freeFocusId = state.FreeFocusId ?? string.Empty;
        string freeFocusProfileId = state.FreeFocusProfileId ?? string.Empty;

        if (phase == PomodoroPhase.FreeFocus)
        {
            TimeSpan freeRemaining = state.Remaining < TimeSpan.Zero ? TimeSpan.Zero
                : state.Remaining > MaxRestorableFreeFocus ? MaxRestorableFreeFocus : state.Remaining;
            return state with
            {
                Phase = phase,
                PhaseDuration = TimeSpan.Zero,
                Remaining = freeRemaining,
                PlanTotal = 0,
                PlanCycle = 0,
                PlanFocusDuration = planFocus,
                PlanBreakDuration = planBreak,
                LongBreakEvery = longBreakEvery,
                LongBreakDuration = longBreak,
                SessionGoal = sessionGoal,
                FreeFocusId = freeFocusId,
                FreeFocusProfileId = freeFocusProfileId,
            };
        }

        TimeSpan phaseDuration = state.PhaseDuration;
        if (phaseDuration < TimeSpan.Zero || phaseDuration > MaxRestorableDuration
            || (phaseDuration == TimeSpan.Zero && phase != PomodoroPhase.Prep))
            phaseDuration = DurationFor(phase, settings);

        TimeSpan remaining = state.Remaining;
        if (remaining < TimeSpan.Zero) remaining = phaseDuration; // corrupt: never finish the phase immediately
        if (remaining > phaseDuration) remaining = phaseDuration;

        int planTotal = Math.Clamp(state.PlanTotal, 0, MaxCycles);
        int planCycle = planTotal == 0 ? 0 : Math.Clamp(state.PlanCycle <= 0 ? 1 : state.PlanCycle, 1, planTotal);

        return state with
        {
            Phase = phase,
            PhaseDuration = phaseDuration,
            Remaining = remaining,
            PlanTotal = planTotal,
            PlanCycle = planCycle,
            PlanFocusDuration = planFocus,
            PlanBreakDuration = planBreak,
            LongBreakEvery = longBreakEvery,
            LongBreakDuration = longBreak,
            SessionGoal = sessionGoal,
            FreeFocusId = freeFocusId,
            FreeFocusProfileId = freeFocusProfileId,
        };
    }

    private static TimeSpan RestorableDuration(TimeSpan value, TimeSpan fallback) =>
        value > TimeSpan.Zero && value <= MaxRestorableDuration ? value : fallback;

    /// <summary>Stops counting down and keeps the remaining time. A plan stays active.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _controlsLocked) return;
            if (_running)
            {
                _remainingAtStart = RemainingLocked(_clock());
                _running = false;
                CancelTimerLocked();
            }
        }

        RaiseChanged();
    }

    public void Toggle()
    {
        bool running;
        lock (_gate) running = _running;
        if (running) Pause();
        else Start();
    }

    /// <summary>
    /// The main button. Running: pauses. Paused in the middle of a phase or inside a plan: resumes.
    /// Fresh focus with no plan: starts a plan of <paramref name="cycles"/> pomodoros. Any other fresh phase: starts it alone.
    /// </summary>
    public void Play(int cycles)
    {
        bool running;
        bool freshFocus;
        lock (_gate)
        {
            running = _running;
            freshFocus = !_running && _planTotal == 0 && _phase == PomodoroPhase.Focus && _remainingAtStart == _phaseDuration;
        }

        if (running) Pause();
        else if (freshFocus) StartPlan(cycles);
        else Start();
    }

    /// <summary>
    /// Changes the number of pomodoros of the active plan, clamped to the current pomodoro..<see cref="MaxCycles"/>.
    /// Normally allowed while controls are locked because the countdown is untouched. A caller can lock plan changes
    /// for a protected session. Returns false, with no event, when no plan is active, changes are locked, or the value
    /// did not change.
    /// </summary>
    public bool SetPlanTotal(int total)
    {
        lock (_gate)
        {
            if (_disposed || _planTotal == 0 || _planChangesLocked) return false;
            var clamped = Math.Clamp(total, Math.Max(MinCycles, _planCycle), MaxCycles);
            if (clamped == _planTotal) return false;
            _planTotal = clamped;
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Time until everything the Play button would run is done: the rest of the active plan; a fresh focus with no
    /// plan, as a plan of <paramref name="idleCycles"/> pomodoros; a break on its own, its remaining time plus that plan;
    /// otherwise just the remaining time of the current phase.
    /// </summary>
    public TimeSpan TimeToFinish(int idleCycles)
    {
        var settings = _settings();
        lock (_gate)
        {
            var remaining = RemainingLocked(_clock());
            if (_phase == PomodoroPhase.FreeFocus) return TimeSpan.Zero;
            if (_planTotal > 0)
            {
                var result = remaining;
                if (_phase == PomodoroPhase.Focus) result += BreakForCycleLocked(_planCycle);
                for (int cycle = _planCycle + 1; cycle <= _planTotal; cycle++)
                    result += _planFocusDuration + BreakForCycleLocked(cycle);
                return result;
            }

            int cycles = Math.Clamp(idleCycles, MinCycles, MaxCycles);
            var freshFocus = !_running && _phase == PomodoroPhase.Focus && _remainingAtStart == _phaseDuration;
            if (freshFocus)
            {
                return NewPlanDuration(settings, cycles);
            }

            // A break on its own: its remaining time, then the plan Play starts once it ends, with the same count.
            if (_phase == PomodoroPhase.Break)
            {
                return remaining + NewPlanDuration(settings, cycles);
            }

            return remaining;
        }
    }

    /// <summary>Stops and restores the full duration of the current phase. With a plan active, clears it and returns to a fresh focus.</summary>
    public void Reset()
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked) return;
            StopLocked();
            _awaitingNextPhase = false;
            _prepareNotified = false;
            if (_planTotal > 0 || _phase == PomodoroPhase.FreeFocus)
            {
                ClearPlanLocked();
                _phase = PomodoroPhase.Focus;
                _phaseDuration = FocusDuration(settings);
            }
            _remainingAtStart = _phaseDuration;
        }

        RaiseChanged();
    }

    /// <summary>Advance a plan without cancelling it, while respecting its automatic/manual setting.</summary>
    public bool SkipPhase()
    {
        PomodoroTransition transition;
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked || _planTotal == 0) return false;
            bool wasRunning = _running;
            transition = CompletePhaseLocked(settings);
            if (!wasRunning && _running)
            {
                StopLocked();
                _awaitingNextPhase = true;
                transition = transition with { AutoStarted = false };
            }

            transition = transition with { Skipped = true };
        }
        RaiseChanged();
        SafeEvents.Raise(Transitioned, transition, ReportListenerFailure);
        return true;
    }

    /// <summary>Change the current phase's remaining duration without discarding its plan.</summary>
    public bool AdjustMinutes(int minutes)
    {
        lock (_gate)
        {
            if (_disposed || _controlsLocked || _phase == PomodoroPhase.FreeFocus || minutes == 0 || _awaitingNextPhase) return false;
            var now = _clock();
            var remaining = RemainingLocked(now);
            var adjusted = remaining + TimeSpan.FromMinutes(Math.Clamp(minutes, -MaxMinutes, MaxMinutes));
            if (adjusted < TimeSpan.FromSeconds(1) || adjusted > TimeSpan.FromMinutes(MaxMinutes)) return false;
            _phaseDuration += adjusted - remaining;
            _remainingAtStart = adjusted;
            if (_running) { _startedAt = now; ArmLocked(DelayFor(adjusted)); }
        }
        RaiseChanged();
        return true;
    }

    /// <summary>Stops and loads the configured duration of <paramref name="phase"/>. Clears any plan.</summary>
    public void SetPhase(PomodoroPhase phase)
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked) return;
            StopLocked();
            ClearPlanLocked();
            _awaitingNextPhase = false;
            _prepareNotified = false;
            _phase = phase;
            _phaseDuration = DurationFor(phase, settings);
            _remainingAtStart = _phaseDuration;
        }

        RaiseChanged();
    }

    /// <summary>Sets the duration of the CURRENT phase in minutes (1..120) and resets remaining to it. Does not change settings. Clears any plan.</summary>
    public void SetMinutes(int minutes)
    {
        var clamped = TimeSpan.FromMinutes(Math.Clamp(minutes, MinMinutes, MaxMinutes));
        lock (_gate)
        {
            if (_disposed || _controlsLocked) return;
            StopLocked();
            ClearPlanLocked();
            _awaitingNextPhase = false;
            _prepareNotified = false;
            _phaseDuration = clamped;
            _remainingAtStart = clamped;
        }

        RaiseChanged();
    }

    /// <summary>Refreshes the prepared duration, but never resets a running, paused or pending plan.</summary>
    public bool RefreshConfigurationIfIdle()
    {
        var settings = _settings();
        lock (_gate)
        {
            if (_disposed || _controlsLocked || _running || _awaitingNextPhase || _planTotal > 0 || _remainingAtStart != _phaseDuration) return false;
            _phaseDuration = DurationFor(_phase, settings);
            _remainingAtStart = _phaseDuration;
        }
        RaiseChanged();
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            CancelTimerLocked();
        }
    }

    private void OnTick(int generation)
    {
        var settings = _settings();
        PomodoroTransition? transition = null;
        bool warn = false;

        lock (_gate)
        {
            if (_disposed || !_running || generation != _generation) return;

            // The fired timer is spent; replace it below if the countdown continues.
            _tick?.Dispose();
            _tick = null;

            var remaining = RemainingLocked(_clock());
            if (_phase == PomodoroPhase.FreeFocus)
            {
                ArmLocked(TimeSpan.FromSeconds(1));
            }
            else if (remaining > TimeSpan.Zero)
            {
                if (_phase == PomodoroPhase.Focus && !_prepareNotified && remaining <= TimeSpan.FromSeconds(30))
                {
                    _prepareNotified = true;
                    warn = true;
                }
                ArmLocked(DelayFor(remaining));
            }
            else
            {
                transition = CompletePhaseLocked(settings);
            }
        }

        RaiseChanged();
        if (warn) SafeEvents.Raise(BreakApproaching, ReportListenerFailure);
        if (transition is { } t)
        {
            SafeEvents.Raise(PhaseCompleted, t.Ended, ReportListenerFailure);
            SafeEvents.Raise(Transitioned, t, ReportListenerFailure);
        }
    }

    /// <summary>
    /// Switches to the next phase when the countdown reaches zero. Without a plan the timer stops on the next phase.
    /// With a plan, a focus prepares its break and a break prepares the next focus, automatically or waiting for Start; the last break
    /// ends the plan and the timer stops on a fresh focus. Caller holds the lock.
    /// </summary>
    private PomodoroTransition CompletePhaseLocked(IslandSettings settings)
    {
        var ended = _phase;
        var cycle = _planCycle;
        var total = _planTotal;
        _prepareNotified = false;

        if (total == 0)
        {
            _phase = ended == PomodoroPhase.Focus ? PomodoroPhase.Break : PomodoroPhase.Focus;
            _phaseDuration = DurationFor(_phase, settings);
            _remainingAtStart = _phaseDuration;
            _running = false;
            _awaitingNextPhase = true;
            CancelTimerLocked();
            return new PomodoroTransition(ended, _phase, 0, 0, false, false, _phaseDuration);
        }

        if (ended == PomodoroPhase.Break && cycle >= total)
        {
            ClearPlanLocked();
            _phase = PomodoroPhase.Focus;
            _phaseDuration = FocusDuration(settings);
            _remainingAtStart = _phaseDuration;
            _running = false;
            _awaitingNextPhase = false;
            CancelTimerLocked();
            return new PomodoroTransition(ended, _phase, cycle, total, true, false, _phaseDuration);
        }

        if (ended == PomodoroPhase.Focus)
        {
            _phase = PomodoroPhase.Break;
        }
        else
        {
            _planCycle = cycle + 1;
            _phase = PomodoroPhase.Focus;
        }
        _phaseDuration = _phase == PomodoroPhase.Focus ? _planFocusDuration : BreakForCycleLocked(cycle);
        _remainingAtStart = _phaseDuration;
        _running = _autoAdvance;
        _awaitingNextPhase = !_autoAdvance;
        _startedAt = _clock();
        if (_running) ArmLocked(DelayFor(_remainingAtStart));
        else CancelTimerLocked();
        return new PomodoroTransition(ended, _phase, cycle, total, false, _running, _phaseDuration);
    }

    /// <summary>Time left at the clock's current instant. Caller holds the lock.</summary>
    private TimeSpan RemainingLocked(DateTimeOffset now)
    {
        if (!_running) return _remainingAtStart;
        if (_phase == PomodoroPhase.FreeFocus) return _remainingAtStart + (now - _startedAt);
        var left = _remainingAtStart - (now - _startedAt);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>
    /// Delay to the next whole-second boundary of the remaining time, so each tick lands on a second
    /// (for example 24.3 s remaining: wake after 0.3 s, then every second). Caller holds the lock.
    /// </summary>
    private static TimeSpan DelayFor(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        var whole = TimeSpan.FromTicks(remaining.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);
        var fraction = remaining - whole;
        return fraction > TimeSpan.Zero ? fraction : TimeSpan.FromSeconds(1);
    }

    /// <summary>Cancels the countdown, keeping the phase and remaining time as they are. Caller holds the lock.</summary>
    private void StopLocked()
    {
        if (_running) _remainingAtStart = RemainingLocked(_clock());
        _running = false;
        CancelTimerLocked();
    }

    // Caller holds the lock. Replaces the live timer; the generation bump makes any dispatched callback of the old one a no-op.
    private void ArmLocked(TimeSpan delay)
    {
        CancelTimerLocked();
        var generation = _generation;
        _tick = _scheduler.Schedule(delay, () => OnTick(generation));
    }

    private void CancelTimerLocked()
    {
        _generation++;
        var tick = _tick;
        _tick = null;
        tick?.Dispose();
    }

    private void ClearPlanLocked()
    {
        _planTotal = 0;
        _planCycle = 0;
    }

    private TimeSpan BreakForCycleLocked(int cycle) => _longBreakEvery > 0 && cycle > 0 && cycle % _longBreakEvery == 0
        ? _longBreakDuration : _planBreakDuration;

    private static TimeSpan NewPlanDuration(IslandSettings settings, int cycles)
    {
        var duration = PomodoroForecast.ForNewPlan(cycles, FocusDuration(settings), BreakDuration(settings));
        if (!settings.PomodoroLongBreakEnabled) return duration;
        int count = cycles / Math.Clamp(settings.PomodoroLongBreakEvery, 1, MaxCycles);
        return duration + TimeSpan.FromTicks((PhaseMinutes(settings.PomodoroLongBreakMinutes) - BreakDuration(settings)).Ticks * count);
    }

    private void RaiseChanged() => SafeEvents.Raise(Changed, ReportListenerFailure);

    private void ReportListenerFailure(Exception ex)
    {
        Action<Exception>? sink = ListenerFailed;
        if (sink is null) return;
        foreach (Action<Exception> subscriber in sink.GetInvocationList().Cast<Action<Exception>>())
        {
            try { subscriber(ex); }
            catch (Exception) { /* A failing error sink must not bring down the timer either. */ }
        }
    }

    private static TimeSpan FocusDuration(IslandSettings s) => TimeSpan.FromMinutes(ClampSettingMinutes(s.PomodoroFocusMinutes));

    private static TimeSpan BreakDuration(IslandSettings s) => TimeSpan.FromMinutes(ClampSettingMinutes(s.PomodoroBreakMinutes));

    private static TimeSpan DurationFor(PomodoroPhase phase, IslandSettings s) => phase switch
    {
        PomodoroPhase.Focus => FocusDuration(s),
        PomodoroPhase.Break => BreakDuration(s),
        _ => TimeSpan.FromMinutes(Math.Clamp(s.PomodoroPrepMinutes, 0, 15)),
    };

    // A zero or negative setting would complete immediately; clamp to the same range as SetMinutes.
    private static int ClampSettingMinutes(int minutes) => Math.Clamp(minutes, MinMinutes, MaxMinutes);

    private static TimeSpan PhaseMinutes(int minutes) => TimeSpan.FromMinutes(ClampSettingMinutes(minutes));

    /// <summary>
    /// How many whole focus-plus-break pairs fit in <paramref name="window"/>, capped at <see cref="MaxCycles"/>. A plan of
    /// that many pairs ends inside the window. Zero when the window is shorter than one pair.
    /// </summary>
    public static int CyclesFor(TimeSpan window, int focusMinutes, int breakMinutes)
    {
        if (window <= TimeSpan.Zero) return 0;
        long pairTicks = (PhaseMinutes(focusMinutes) + PhaseMinutes(breakMinutes)).Ticks;
        return (int)Math.Min(window.Ticks / pairTicks, MaxCycles);
    }

    /// <summary>Cycles fitting the window with the current optional long-break settings.</summary>
    public int CyclesForWindow(TimeSpan window, int focusMinutes, int breakMinutes)
    {
        var settings = _settings() with { PomodoroFocusMinutes = focusMinutes, PomodoroBreakMinutes = breakMinutes };
        int count = 0;
        while (count < MaxCycles && NewPlanDuration(settings, count + 1) <= window) count++;
        return count;
    }
}
