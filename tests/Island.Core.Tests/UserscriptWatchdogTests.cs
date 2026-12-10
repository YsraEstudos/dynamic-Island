using Island.Core.Focus;

namespace Island.Core.Tests;

/// <summary>The pure heartbeat decision: armed only by a real ping, stale only past the threshold,
/// and never punished while no browsable page is open.</summary>
public class UserscriptWatchdogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Never_armed_never_punishes()
    {
        var watchdog = new UserscriptWatchdog();

        var decision = watchdog.Evaluate(T0.AddHours(5), browsablePageOpen: true);

        Assert.Equal(UserscriptWatchdogDecision.None, decision);
        Assert.False(watchdog.IsArmed);
        Assert.False(watchdog.IsPunished);
    }

    [Fact]
    public void First_heartbeat_arms_without_punishment()
    {
        var watchdog = new UserscriptWatchdog();

        bool wasPunished = watchdog.OnHeartbeat(T0);

        Assert.False(wasPunished);
        Assert.True(watchdog.IsArmed);
        Assert.Equal(T0, watchdog.LastHeartbeatUtc);
    }

    [Fact]
    public void Not_yet_stale_does_not_punish()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0);

        var decision = watchdog.Evaluate(T0.Add(UserscriptWatchdog.StaleAfter) - TimeSpan.FromSeconds(1), browsablePageOpen: true);

        Assert.Equal(UserscriptWatchdogDecision.None, decision);
        Assert.False(watchdog.IsPunished);
    }

    [Fact]
    public void Stale_without_a_browsable_page_defers_then_punishes_when_one_opens()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0);
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);

        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(stale, browsablePageOpen: false));
        Assert.False(watchdog.IsPunished);

        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale.AddSeconds(30), browsablePageOpen: true));
        Assert.True(watchdog.IsPunished);
    }

    [Fact]
    public void Punishes_exactly_once_until_a_heartbeat_returns()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0);
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);

        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale, browsablePageOpen: true));
        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(stale.AddMinutes(5), browsablePageOpen: true));

        Assert.True(watchdog.OnHeartbeat(stale.AddMinutes(6)));
        Assert.False(watchdog.IsPunished);
        Assert.False(watchdog.OnHeartbeat(stale.AddMinutes(7)));
    }

    [Fact]
    public void MarkPunished_restores_the_punished_state_without_arming()
    {
        var watchdog = new UserscriptWatchdog();

        watchdog.MarkPunished(T0);

        Assert.True(watchdog.IsPunished);
        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(T0.AddHours(1), browsablePageOpen: true));
        Assert.True(watchdog.OnHeartbeat(T0.AddHours(1)));
        Assert.False(watchdog.IsPunished);
    }
}
