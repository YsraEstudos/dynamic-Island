using Island.Core.Focus;

namespace Island.Core.Tests;

/// <summary>The pure heartbeat decision, per script instance: armed only by a real ping, stale only past
/// the threshold, and never punished while that instance's browser has no browsable page open.</summary>
public class UserscriptWatchdogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Never_armed_never_punishes()
    {
        var watchdog = new UserscriptWatchdog();

        var decision = watchdog.Evaluate(T0.AddHours(5), _ => true, out string staleSource);

        Assert.Equal(UserscriptWatchdogDecision.None, decision);
        Assert.Equal(string.Empty, staleSource);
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

        var decision = watchdog.Evaluate(T0.Add(UserscriptWatchdog.StaleAfter) - TimeSpan.FromSeconds(1), _ => true, out _);

        Assert.Equal(UserscriptWatchdogDecision.None, decision);
        Assert.False(watchdog.IsPunished);
    }

    [Fact]
    public void Stale_without_a_browsable_page_defers_then_punishes_when_one_opens()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0);
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);

        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(stale, _ => false, out _));
        Assert.False(watchdog.IsPunished);

        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale.AddSeconds(30), _ => true, out string staleSource));
        Assert.Equal(string.Empty, staleSource); // legacy unidentified script
        Assert.True(watchdog.IsPunished);
    }

    [Fact]
    public void Punishes_exactly_once_until_a_heartbeat_returns()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0);
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);

        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale, _ => true, out _));
        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(stale.AddMinutes(5), _ => true, out _));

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
        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(T0.AddHours(1), _ => true, out _));
        Assert.True(watchdog.OnHeartbeat(T0.AddHours(1)));
        Assert.False(watchdog.IsPunished);
    }

    [Fact]
    public void NormalizeSource_lowercases_and_rejects_invalid_keys()
    {
        Assert.Equal("edge-x7k2", UserscriptWatchdog.NormalizeSource(" Edge-X7K2 "));
        Assert.Equal(string.Empty, UserscriptWatchdog.NormalizeSource(null));
        Assert.Equal(string.Empty, UserscriptWatchdog.NormalizeSource("bad source!"));
        Assert.Equal(string.Empty, UserscriptWatchdog.NormalizeSource(new string('a', 65)));
    }

    [Fact]
    public void One_stale_instance_punishes_even_while_another_keeps_pinging()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0, "edge-inst1");
        watchdog.OnHeartbeat(T0.AddSeconds(170), "chrome-inst2");

        var decision = watchdog.Evaluate(T0.AddSeconds(181), _ => true, out string staleSource);

        Assert.Equal(UserscriptWatchdogDecision.Punish, decision);
        Assert.Equal("edge-inst1", staleSource);
        Assert.Equal("edge-inst1", watchdog.PunishedSource);
    }

    [Fact]
    public void Another_instances_heartbeat_does_not_lift_the_punishment()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0, "edge-inst1");
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);
        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale, _ => true, out _));

        Assert.False(watchdog.OnHeartbeat(stale.AddSeconds(10), "chrome-inst2"));
        Assert.True(watchdog.IsPunished);

        Assert.True(watchdog.OnHeartbeat(stale.AddSeconds(20), "edge-inst1"));
        Assert.False(watchdog.IsPunished);
        Assert.Null(watchdog.PunishedSource);
    }

    [Fact]
    public void Stale_instance_whose_browser_is_closed_does_not_punish()
    {
        var watchdog = new UserscriptWatchdog();
        watchdog.OnHeartbeat(T0, "edge-inst1");
        DateTimeOffset stale = T0.Add(UserscriptWatchdog.StaleAfter).AddSeconds(1);

        // Edge fully closed (its page check is false), Chrome still browsable and fresh.
        Assert.Equal(UserscriptWatchdogDecision.None, watchdog.Evaluate(stale, source => source != "edge-inst1", out _));
        Assert.False(watchdog.IsPunished);

        // Edge reopened with a browsable page, script still gone: now it punishes.
        Assert.Equal(UserscriptWatchdogDecision.Punish, watchdog.Evaluate(stale.AddSeconds(30), _ => true, out string staleSource));
        Assert.Equal("edge-inst1", staleSource);
    }
}
