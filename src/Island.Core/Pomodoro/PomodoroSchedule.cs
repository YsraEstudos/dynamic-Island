using Island.Core.Abstractions;
using Island.Core.Application;

namespace Island.Core.Pomodoro;

/// <summary>What a scheduled start runs: a normal Focus plan, or an Angry (locked) plan.</summary>
public enum ScheduledStartMode { Focus, Angry }

/// <summary>
/// One pending scheduled start. <see cref="Id"/> identifies it, so it can be removed on its own. The plan runs
/// <see cref="Cycles"/> focus/break pairs of the given lengths, so it ends at <see cref="End"/>.
/// </summary>
public sealed record ScheduledStart(Guid Id, DateTimeOffset At, ScheduledStartMode Mode, int Cycles,
    int FocusMinutes = PomodoroTimer.DefaultFocusMinutes, int BreakMinutes = PomodoroTimer.DefaultBreakMinutes)
{
    /// <summary>When the last break of the plan ends.</summary>
    public DateTimeOffset End => At + TimeSpan.FromMinutes(Cycles * (FocusMinutes + BreakMinutes));
}

/// <summary>
/// Holds scheduled starts of a pomodoro plan, each at its own date and time. When a time comes it starts the plan
/// by itself: a fresh Focus plan, or an Angry session. It never overrides a plan that is already locked by an
/// Angry session. Only the earliest start is armed on the scheduler at a time. With a persistence adapter the starts are
/// saved after every change and loaded again on construction, so a start for tomorrow survives a restart. A start
/// that came due while the app was closed still fires when the app loads, as long as it is at most 4 hours past
/// due; older saved starts are dropped. Thread-safe.
/// </summary>
public sealed class PomodoroSchedule : IDisposable
{
    // The start is checked against the clock at least this often, so a PC that slept past the time starts it on wake
    // instead of waiting out a long one-shot delay that does not count the sleep.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    // A saved start missed while the app was closed (or the PC was off) still fires when the app loads, as long as it
    // was due at most this long ago. Older saved starts are dropped instead of firing hours late.
    private static readonly TimeSpan LoadGrace = TimeSpan.FromHours(4);

    private static readonly Comparison<ScheduledStart> ByTime = (a, b) => a.At.CompareTo(b.At);

    private readonly PomodoroTimer _timer;
    private readonly AngryPomodoro _angry;
    private readonly IIslandScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly IPomodoroScheduleStore? _store;

    // Guards the fields below. Timer calls and events happen outside it.
    private readonly object _gate = new();
    // Sorted by At, earliest first.
    private readonly List<ScheduledStart> _starts = new();
    private IDisposable? _handle;
    // Bumped whenever the armed callback is replaced or cancelled, so a callback that was already dispatched does nothing.
    private int _generation;
    private bool _disposed;

    /// <summary>
    /// <paramref name="store"/> persists scheduled starts; null keeps them in memory only.
    /// A missing or broken file means no saved starts.
    /// </summary>
    public PomodoroSchedule(PomodoroTimer timer, AngryPomodoro angry, IIslandScheduler scheduler,
        Func<DateTimeOffset>? clock = null, IPomodoroScheduleStore? store = null)
        : this(timer, angry, scheduler, clock is null ? TimeProvider.System : DelegateTimeProvider.FromOffsetClock(clock), store)
    {
    }

    /// <summary>
    /// <paramref name="store"/> persists scheduled starts; null keeps them in memory only.
    /// A missing or broken file means no saved starts.
    /// </summary>
    public PomodoroSchedule(PomodoroTimer timer, AngryPomodoro angry, IIslandScheduler scheduler,
        TimeProvider timeProvider, IPomodoroScheduleStore? store = null)
    {
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _angry = angry ?? throw new ArgumentNullException(nameof(angry));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _store = store;

        // Starts already due are armed with zero delay, so they fire on the scheduler, after the caller can subscribe.
        var now = _timeProvider.GetLocalNow();
        lock (_gate)
        {
            if (_store is not null)
            {
                _starts.AddRange(_store.Load().Where(s => Enum.IsDefined(s.Mode) && s.At >= now - LoadGrace)
                    .Select(s => s with { Cycles = Math.Clamp(s.Cycles, PomodoroTimer.MinCycles, PomodoroTimer.MaxCycles) }));
                _starts.Sort(ByTime);
            }
            RearmLocked(now);
        }
    }

    /// <summary>The scheduled starts, earliest first. A snapshot: later changes do not show in it.</summary>
    public IReadOnlyList<ScheduledStart> Starts
    {
        get
        {
            lock (_gate) return _starts.ToArray();
        }
    }

    /// <summary>The earliest scheduled start, or null when nothing is scheduled.</summary>
    public ScheduledStart? Pending
    {
        get
        {
            lock (_gate) return _starts.Count > 0 ? _starts[0] : null;
        }
    }

    /// <summary>Raised after a start is added, removed, cancelled or fired. Arbitrary thread, never under the internal lock.</summary>
    public event Action? Changed;

    /// <summary>
    /// Schedules a start at <paramref name="at"/>. <paramref name="cycles"/> is clamped to
    /// <see cref="PomodoroTimer.MinCycles"/>..<see cref="PomodoroTimer.MaxCycles"/>. A time that is not ahead of now
    /// fires at once and is not stored, so the result is null then. Otherwise returns the stored start, or null when
    /// disposed.
    /// </summary>
    public ScheduledStart? Add(DateTimeOffset at, ScheduledStartMode mode, int cycles)
        => Insert(at, mode, cycles, PomodoroTimer.DefaultFocusMinutes, PomodoroTimer.DefaultBreakMinutes);

    /// <summary>
    /// Schedules a start whose plan fills <paramref name="at"/>..<paramref name="end"/> with focus/break pairs of the given
    /// lengths: as many whole pairs as fit, so the plan ends by <paramref name="end"/>. Same rules as
    /// <see cref="Add(DateTimeOffset, ScheduledStartMode, int)"/> otherwise.
    /// </summary>
    public ScheduledStart? Add(DateTimeOffset at, DateTimeOffset end, ScheduledStartMode mode, int focusMinutes, int breakMinutes)
        => Insert(at, mode, _timer.CyclesForWindow(end - at, focusMinutes, breakMinutes), focusMinutes, breakMinutes);

    /// <summary>
    /// Replaces the start with <paramref name="id"/> by one at <paramref name="at"/>..<paramref name="end"/>, keeping its id
    /// and its place in the list. Returns false when there is no such start, when disposed, or when <paramref name="at"/>
    /// is not ahead of now.
    /// </summary>
    public bool Update(Guid id, DateTimeOffset at, DateTimeOffset end, ScheduledStartMode mode, int focusMinutes, int breakMinutes)
    {
        lock (_gate)
        {
            if (_disposed) return false;

            var now = _timeProvider.GetLocalNow();
            int index = _starts.FindIndex(s => s.Id == id);
            if (index < 0 || at <= now) return false;

            _starts[index] = MakeStart(id, at, _timer.CyclesForWindow(end - at, focusMinutes, breakMinutes), mode, focusMinutes, breakMinutes);
            _starts.Sort(ByTime);
            Save();
            RearmLocked(now);
        }

        RaiseChanged();
        return true;
    }

    private ScheduledStart? Insert(DateTimeOffset at, ScheduledStartMode mode, int cycles, int focusMinutes, int breakMinutes)
    {
        var start = MakeStart(Guid.NewGuid(), at, cycles, mode, focusMinutes, breakMinutes);

        bool due;
        lock (_gate)
        {
            if (_disposed) return null;

            var now = _timeProvider.GetLocalNow();
            due = at <= now;
            if (!due)
            {
                _starts.Add(start);
                _starts.Sort(ByTime);
                Save();
                RearmLocked(now);
            }
        }

        if (due)
        {
            RunDue(start);
            return null;
        }

        RaiseChanged();
        return start;
    }

    /// <summary>Removes one start by its <see cref="ScheduledStart.Id"/>. Returns false when no such start exists.</summary>
    public bool Remove(Guid id)
    {
        lock (_gate)
        {
            if (_disposed) return false;

            int index = _starts.FindIndex(s => s.Id == id);
            if (index < 0) return false;

            _starts.RemoveAt(index);
            Save();
            RearmLocked(_timeProvider.GetLocalNow());
        }

        RaiseChanged();
        return true;
    }

    /// <summary>Removes all scheduled starts.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_disposed || _starts.Count == 0) return;

            _starts.Clear();
            Save();
            RearmLocked(_timeProvider.GetLocalNow());
        }

        RaiseChanged();
    }

    /// <summary>
    /// Next local occurrence of a clock time: today if it is still ahead of <paramref name="now"/>, otherwise tomorrow.
    /// The result keeps the offset of <paramref name="now"/>.
    /// </summary>
    public static DateTimeOffset NextOccurrence(TimeOnly time, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.DateTime);
        var candidate = new DateTimeOffset(today.ToDateTime(time), now.Offset);
        return candidate > now ? candidate : candidate.AddDays(1);
    }

    /// <summary>A local date and time as an offset time, keeping the offset of <paramref name="now"/>.</summary>
    public static DateTimeOffset At(DateOnly date, TimeOnly time, DateTimeOffset now) =>
        new(date.ToDateTime(time), now.Offset);

    /// <summary>Drops every start in memory without firing it. Saved starts stay on disk for the next run.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _starts.Clear();
            CancelLocked();
        }
    }

    // Caller holds the lock. Cancels the armed callback and arms one for the earliest start, if there is any.
    private void RearmLocked(DateTimeOffset now)
    {
        CancelLocked();
        if (_starts.Count == 0) return;

        ArmLocked(_generation, _starts[0].At - now);
    }

    // Caller holds the lock.
    private void ArmLocked(int generation, TimeSpan left)
    {
        TimeSpan delay = left <= TimeSpan.Zero ? TimeSpan.Zero : left < CheckInterval ? left : CheckInterval;
        _handle = _scheduler.Schedule(delay, () => Check(generation));
    }

    // Takes the earliest start once the clock reaches it; until then waits for the next check.
    private void Check(int generation)
    {
        ScheduledStart due;
        lock (_gate)
        {
            if (_disposed || generation != _generation || _starts.Count == 0) return;

            var now = _timeProvider.GetLocalNow();
            if (_starts[0].At > now)
            {
                RearmLocked(now);
                return;
            }

            due = _starts[0];
            _starts.RemoveAt(0);
            Save();
            // Arms the next start. When it is due too it fires at once, so several due starts run in time order.
            RearmLocked(now);
        }

        RunDue(due);
    }

    // Runs outside the lock: announces that the start was taken, then starts the plan.
    private void RunDue(ScheduledStart start)
    {
        RaiseChanged();

        // An Angry session owns the timer; a new plan must not replace it.
        if (_timer.ControlsLocked || _angry.IsSessionActive) return;

        _timer.Reset();
        if (start.Mode == ScheduledStartMode.Focus)
        {
            _timer.StartPlan(start.Cycles, null, start.FocusMinutes, start.BreakMinutes);
        }
        else
        {
            // Reset keeps the phase when no plan was active, so force a fresh focus before engaging.
            if (_timer.Phase != PomodoroPhase.Focus) _timer.SetPhase(PomodoroPhase.Focus);
            _angry.Engage(start.Cycles, start.FocusMinutes, start.BreakMinutes);
        }
    }

    private static ScheduledStart MakeStart(Guid id, DateTimeOffset at, int cycles, ScheduledStartMode mode, int focusMinutes, int breakMinutes) =>
        new(id, at, mode, Math.Clamp(cycles, PomodoroTimer.MinCycles, PomodoroTimer.MaxCycles),
            Math.Clamp(focusMinutes, PomodoroTimer.MinMinutes, PomodoroTimer.MaxMinutes),
            Math.Clamp(breakMinutes, PomodoroTimer.MinMinutes, PomodoroTimer.MaxMinutes));

    // Caller holds the lock. Cancels the live callback and bumps the generation so a dispatched one does nothing.
    private void CancelLocked()
    {
        _generation++;
        var handle = _handle;
        _handle = null;
        handle?.Dispose();
    }

    // Caller holds the lock. The adapter owns serialization and recovery.
    private void Save() => _store?.Save(_starts.ToArray());

    private void RaiseChanged() => SafeEvents.Raise(Changed, ex => System.Diagnostics.Trace.TraceWarning("Changed listener failed: {0}", ex));
}
