using Island.Core.Application;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;

namespace Island.Core.Tests;

public class SafeEventsTests
{
    private static readonly DateTimeOffset Start0 = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_throwing_subscriber_does_not_stop_the_others_and_is_reported()
    {
        var calls = new List<string>();
        var errors = new List<Exception>();
        Action handler = () => calls.Add("first");
        handler += () => throw new InvalidOperationException("boom");
        handler += () => calls.Add("third");

        SafeEvents.Raise(handler, errors.Add);

        Assert.Equal(["first", "third"], calls);
        Assert.IsType<InvalidOperationException>(Assert.Single(errors));
    }

    [Fact]
    public void A_throwing_error_sink_is_swallowed()
    {
        Action<int> handler = _ => throw new InvalidOperationException();
        SafeEvents.Raise(handler, 1, _ => throw new InvalidOperationException("sink"));
    }

    [Fact]
    public void A_timer_subscriber_that_throws_on_tick_neither_escapes_nor_blocks_the_phase_transition()
    {
        var scheduler = new ManualScheduler();
        var settings = new IslandSettings();
        using var timer = new PomodoroTimer(scheduler, () => settings, () => Start0 + scheduler.Now);
        var failures = new List<Exception>();
        var transitions = new List<PomodoroTransition>();
        timer.ListenerFailed += failures.Add;
        timer.Changed += () => throw new InvalidOperationException("broken widget");
        timer.Transitioned += transitions.Add;

        timer.Start();
        scheduler.Advance(timer.Remaining + TimeSpan.FromSeconds(1));

        Assert.Single(transitions);
        Assert.NotEmpty(failures);
        Assert.All(failures, ex => Assert.IsType<InvalidOperationException>(ex));
    }

    [Fact]
    public void The_system_scheduler_reports_a_throwing_callback_instead_of_crashing()
    {
        using var failed = new ManualResetEventSlim(false);
        Exception? reported = null;
        var scheduler = new SystemIslandScheduler(ex => { reported = ex; failed.Set(); });

        using IDisposable _ = scheduler.Schedule(TimeSpan.Zero, () => throw new InvalidOperationException("tick"));

        Assert.True(failed.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsType<InvalidOperationException>(reported);
    }
}
