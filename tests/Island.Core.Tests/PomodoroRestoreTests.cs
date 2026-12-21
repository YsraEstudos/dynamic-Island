using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;

namespace Island.Core.Tests;

/// <summary>Restoring a saved timer validates impossible values and keeps the "already warned" flag.</summary>
public sealed class PomodoroRestoreTests
{
    [Fact]
    public void Old_json_without_prepare_notified_still_deserializes()
    {
        const string json = """{"Phase":0,"PhaseDuration":"00:25:00","Remaining":"00:10:00","Running":true,"PlanTotal":0,"PlanCycle":0,"PlanFocusDuration":"00:25:00","PlanBreakDuration":"00:05:00","AutoAdvance":true,"SessionGoal":"","AwaitingNextPhase":false}""";

        PomodoroTimerState? state = System.Text.Json.JsonSerializer.Deserialize<PomodoroTimerState>(json);

        Assert.NotNull(state);
        Assert.False(state!.PrepareNotified);

        string roundTrip = System.Text.Json.JsonSerializer.Serialize(state with { PrepareNotified = true });
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<PomodoroTimerState>(roundTrip)!.PrepareNotified);
    }

    [Fact]
    public void Play_after_restart_does_not_repeat_the_break_warning()
    {
        var settings = new IslandSettings { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1 };
        var scheduler = new ManualScheduler();
        using var first = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        int firstWarnings = 0;
        first.BreakApproaching += () => firstWarnings++;
        first.StartPlan(1);
        scheduler.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, firstWarnings);

        PomodoroTimerState captured = first.Capture();
        Assert.True(captured.PrepareNotified);
        Assert.Equal(TimeSpan.FromSeconds(30), captured.Remaining);

        var restartedScheduler = new ManualScheduler();
        using var restored = new PomodoroTimer(restartedScheduler, () => settings, () => DateTimeOffset.UnixEpoch + restartedScheduler.Now);
        int warnings = 0;
        restored.BreakApproaching += () => warnings++;

        restored.Restore(captured with { Running = false });
        restored.Play(1);
        restartedScheduler.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(0, warnings);
        Assert.Equal(TimeSpan.FromSeconds(20), restored.Remaining);
        Assert.True(restored.Capture().PrepareNotified);
    }

    [Fact]
    public void Negative_remaining_is_normalized_instead_of_completing_the_phase()
    {
        var settings = new IslandSettings { PomodoroFocusMinutes = 25, PomodoroBreakMinutes = 5 };
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        var completed = new List<PomodoroPhase>();
        timer.PhaseCompleted += completed.Add;
        PomodoroTimerState corrupt = new(
            PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromSeconds(-5), Running: true,
            PlanTotal: 2, PlanCycle: 1, PlanFocusDuration: TimeSpan.FromMinutes(25),
            PlanBreakDuration: TimeSpan.FromMinutes(5), AutoAdvance: true, SessionGoal: "Estudo",
            AwaitingNextPhase: false);

        Assert.False(PomodoroTimerState.IsConsistent(corrupt));

        timer.Restore(corrupt);

        Assert.Equal(PomodoroPhase.Focus, timer.Phase);
        Assert.True(timer.IsRunning);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Empty(completed);

        scheduler.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(PomodoroPhase.Focus, timer.Phase);
        Assert.Empty(completed);
        Assert.Equal(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(1), timer.Remaining);
        Assert.True(PomodoroTimerState.IsConsistent(timer.Capture()));
    }

    [Fact]
    public void Impossible_cycle_and_durations_are_normalized_on_restore()
    {
        var settings = new IslandSettings { PomodoroFocusMinutes = 25, PomodoroBreakMinutes = 5 };
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        PomodoroTimerState corrupt = new(
            PomodoroPhase.Focus, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(300), Running: false,
            PlanTotal: 2, PlanCycle: 9, PlanFocusDuration: TimeSpan.FromMinutes(-25),
            PlanBreakDuration: TimeSpan.FromHours(30), AutoAdvance: true, SessionGoal: "Estudo",
            AwaitingNextPhase: false, LongBreakEvery: 99, LongBreakDuration: TimeSpan.FromMinutes(-5));

        Assert.False(PomodoroTimerState.IsConsistent(corrupt));

        timer.Restore(corrupt);

        Assert.Equal(2, timer.TotalCycles);
        Assert.Equal(2, timer.Cycle);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.PhaseDuration);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.PlanBreakDuration);
        Assert.False(timer.IsRunning);
        Assert.True(PomodoroTimerState.IsConsistent(timer.Capture()));
    }
}
