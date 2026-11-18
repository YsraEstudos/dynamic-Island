using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;

namespace Island.Core.Tests;

public class PomodoroFlexibleTests
{
    [Fact]
    public void Long_break_is_optional_and_occurs_after_configured_cycles()
    {
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1, PomodoroLongBreakEnabled = true, PomodoroLongBreakEvery = 2, PomodoroLongBreakMinutes = 15 };
        using var timer = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        timer.StartPlan(3);
        scheduler.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(PomodoroPhase.Break, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(15), timer.PhaseDuration);
        Assert.Equal(TimeSpan.FromMinutes(17), timer.TimeToFinish(3));
    }

    [Fact]
    public void Skip_and_adjust_preserve_plan_and_respect_locks()
    {
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => new IslandSettings(), () => DateTimeOffset.UnixEpoch + scheduler.Now);
        timer.StartPlan(2);
        Assert.True(timer.AdjustMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(30), timer.Remaining);
        Assert.True(timer.SkipPhase());
        Assert.Equal(PomodoroPhase.Break, timer.Phase);
        Assert.True(timer.PlanActive);
        timer.ControlsLocked = true;
        Assert.False(timer.SkipPhase());
        Assert.False(timer.AdjustMinutes(-1));
    }

    [Fact]
    public void Free_focus_counts_up_pauses_and_does_not_create_breaks()
    {
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => new IslandSettings(), () => DateTimeOffset.UnixEpoch + scheduler.Now);
        timer.StartFreeFocus();
        scheduler.Advance(TimeSpan.FromMinutes(27));
        Assert.Equal(PomodoroPhase.FreeFocus, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(27), timer.Remaining);
        timer.Pause();
        scheduler.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(TimeSpan.FromMinutes(27), timer.Remaining);
        timer.Start();
        scheduler.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(28), timer.Remaining);
        Assert.False(timer.PlanActive);
    }

    [Fact]
    public void Restored_plan_retains_long_break_schedule()
    {
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1, PomodoroLongBreakEnabled = true, PomodoroLongBreakEvery = 2, PomodoroLongBreakMinutes = 10 };
        using var first = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        first.StartPlan(3);
        scheduler.Advance(TimeSpan.FromMinutes(2));
        var snapshot = first.Capture();
        first.Pause();
        using var restored = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        restored.Restore(snapshot);
        scheduler.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PomodoroPhase.Break, restored.Phase);
        Assert.Equal(TimeSpan.FromMinutes(10), restored.Remaining);
    }

    [Fact]
    public void Skip_in_manual_mode_waits_for_the_next_phase_and_final_skip_ends_the_plan()
    {
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => new IslandSettings { PomodoroAutoAdvance = false }, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        timer.StartPlan(1);
        Assert.True(timer.SkipPhase());
        Assert.Equal(PomodoroPhase.Break, timer.Phase);
        Assert.True(timer.IsAwaitingNextPhase);
        Assert.False(timer.IsRunning);
        Assert.True(timer.SkipPhase());
        Assert.False(timer.PlanActive);
    }

    [Fact]
    public void Scheduled_window_counts_long_breaks_when_calculating_number_of_cycles()
    {
        var settings = new IslandSettings { PomodoroLongBreakEnabled = true, PomodoroLongBreakEvery = 2, PomodoroLongBreakMinutes = 15 };
        using var timer = new PomodoroTimer(new ManualScheduler(), () => settings);
        Assert.Equal(2, timer.CyclesForWindow(TimeSpan.FromMinutes(80), 25, 5));
        Assert.Equal(1, timer.CyclesForWindow(TimeSpan.FromMinutes(69), 25, 5));
    }

    [Fact]
    public void Free_focus_keeps_its_identity_and_elapsed_time_when_restored()
    {
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings { PomodoroProfileId = "work" };
        using var first = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        first.StartFreeFocus();
        scheduler.Advance(TimeSpan.FromMinutes(2));
        var state = first.Capture();
        first.Pause();
        using var restored = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        restored.Restore(state with { Running = false });
        Assert.Equal(state.FreeFocusId, restored.FreeFocusId);
        Assert.Equal("work", restored.FreeFocusProfileId);
        Assert.Equal(TimeSpan.FromMinutes(2), restored.Remaining);
        restored.Start();
        scheduler.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(3), restored.Remaining);
    }

    [Fact]
    public void Configured_preparation_length_replaces_the_default()
    {
        using var timer = new PomodoroTimer(new ManualScheduler(), () => new IslandSettings { PomodoroPrepMinutes = 9 });
        timer.SetPhase(PomodoroPhase.Prep);
        Assert.Equal(TimeSpan.FromMinutes(9), timer.Remaining);
    }

    [Fact]
    public void Skipping_a_paused_phase_does_not_restart_the_timer()
    {
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => new IslandSettings(), () => DateTimeOffset.UnixEpoch + scheduler.Now);
        timer.StartPlan(2);
        timer.Pause();
        Assert.True(timer.SkipPhase());
        Assert.Equal(PomodoroPhase.Break, timer.Phase);
        Assert.False(timer.IsRunning);
        Assert.True(timer.PlanActive);
    }
}
