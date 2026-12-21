using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;

namespace Island.Core.Tests;

/// <summary>The Core clock abstraction is TimeProvider, while the legacy delegate overloads keep working.</summary>
public sealed class ClockUnificationTests
{
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("test-0300", TimeSpan.FromHours(-3), "Test -03", "Test -03");

    [Fact]
    public void PomodoroSchedule_uses_the_injected_time_provider()
    {
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1 };
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), Zone);
        using var timer = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        using var angry = new AngryPomodoro(timer, () => "frase de teste");
        using var schedule = new PomodoroSchedule(timer, angry, scheduler, clock);

        ScheduledStart? start = schedule.Add(clock.GetLocalNow() + TimeSpan.FromSeconds(10), ScheduledStartMode.Focus, 2);

        Assert.NotNull(start);
        Assert.Equal(TimeSpan.FromHours(-3), start!.At.Offset);
        Assert.NotNull(schedule.Pending);
        Assert.False(timer.IsRunning);

        clock.Advance(TimeSpan.FromSeconds(10));
        scheduler.Advance(TimeSpan.FromSeconds(10));

        Assert.True(timer.IsRunning);
        Assert.True(timer.PlanActive);
        Assert.Equal(2, timer.TotalCycles);
        Assert.Null(schedule.Pending);
    }

    [Fact]
    public void PomodoroSchedule_fires_a_start_already_due_from_time_provider_now()
    {
        var scheduler = new ManualScheduler();
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), Zone);
        using var timer = new PomodoroTimer(scheduler, () => new IslandSettings(), () => DateTimeOffset.UnixEpoch + scheduler.Now);
        using var angry = new AngryPomodoro(timer, () => "frase de teste");
        using var schedule = new PomodoroSchedule(timer, angry, scheduler, clock);

        ScheduledStart? start = schedule.Add(clock.GetLocalNow() - TimeSpan.FromSeconds(1), ScheduledStartMode.Focus, 1);

        Assert.Null(start);
        Assert.True(timer.IsRunning);
        Assert.True(timer.PlanActive);
    }

    [Fact]
    public void PomodoroWeeklySchedule_uses_the_injected_time_provider_local_time()
    {
        // 2026-10-27 is a Tuesday; 12:55 UTC is 09:55 local at -03.
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1 };
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 10, 27, 12, 55, 0, TimeSpan.Zero), Zone);
        using var timer = new PomodoroTimer(scheduler, () => settings, () => DateTimeOffset.UnixEpoch + scheduler.Now);
        using var angry = new AngryPomodoro(timer, () => "frase de teste");
        using var weekly = new PomodoroWeeklySchedule(timer, angry, scheduler, clock);

        Assert.True(weekly.TryAdd(DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(10, 8),
            ScheduledStartMode.Focus, 1, 1, "Estudo", out _));
        Assert.False(timer.IsRunning);

        clock.Advance(TimeSpan.FromMinutes(5));
        scheduler.Advance(TimeSpan.FromMinutes(5));

        Assert.True(timer.IsRunning);
        Assert.True(timer.PlanActive);
        Assert.Equal(4, timer.TotalCycles);
    }
}
