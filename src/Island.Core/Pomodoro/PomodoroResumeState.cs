namespace Island.Core.Pomodoro;

/// <summary>
/// The timer as it was when captured, enough to continue it after a restart. <see cref="Remaining"/> is the time left at
/// capture; the time the app spent closed does not count.
/// </summary>
public sealed record PomodoroTimerState(
    PomodoroPhase Phase,
    TimeSpan PhaseDuration,
    TimeSpan Remaining,
    bool Running,
    int PlanTotal,
    int PlanCycle,
    TimeSpan PlanFocusDuration,
    TimeSpan PlanBreakDuration,
    bool AutoAdvance,
    string SessionGoal,
    bool AwaitingNextPhase,
    int LongBreakEvery = 0,
    TimeSpan LongBreakDuration = default,
    string FreeFocusId = "",
    string FreeFocusProfileId = "",
    bool PrepareNotified = false)
{
    /// <summary>
    /// Sanity check for the timer part, so corrupted or hand-edited JSON is not restored. A running timer can never
    /// have more time left than its phase length. Mirrors <c>Island.Windows.Pomodoro.AngryLiveState.IsConsistent</c>,
    /// kept here so the Core can validate its own state.
    /// </summary>
    public static bool IsConsistent(PomodoroTimerState timer)
    {
        if (timer is null) return false;
        if (!Enum.IsDefined(timer.Phase)) return false;
        if (timer.PhaseDuration < TimeSpan.Zero || timer.PhaseDuration > TimeSpan.FromHours(24)) return false;
        if (timer.Remaining < TimeSpan.Zero || (timer.Phase != PomodoroPhase.FreeFocus && timer.Remaining > timer.PhaseDuration + TimeSpan.FromSeconds(1))) return false;
        if (timer.Phase == PomodoroPhase.FreeFocus && (timer.PlanTotal != 0 || timer.Remaining > TimeSpan.FromDays(365))) return false;
        if (timer.PlanTotal < 0 || timer.PlanTotal > PomodoroTimer.MaxCycles) return false;
        if (timer.PlanTotal == 0 ? timer.PlanCycle != 0 : timer.PlanCycle < 1 || timer.PlanCycle > timer.PlanTotal)
            return false;
        if (timer.PlanFocusDuration < TimeSpan.Zero || timer.PlanFocusDuration > TimeSpan.FromHours(24)) return false;
        if (timer.PlanBreakDuration < TimeSpan.Zero || timer.PlanBreakDuration > TimeSpan.FromHours(24)) return false;
        if (timer.LongBreakEvery < 0 || timer.LongBreakEvery > PomodoroTimer.MaxCycles) return false;
        if (timer.LongBreakDuration < TimeSpan.Zero || timer.LongBreakDuration > TimeSpan.FromHours(24)) return false;
        return true;
    }
}
/// <summary>
/// An active Angry session: its timer, whether the focus was locked, the unlock phrase to type, and whether the weekly
/// routine started it (so the block's end still stops it).
/// </summary>
public sealed record AngryResumeState(PomodoroTimerState Timer, bool Locked, string? Phrase, bool Scheduled);
