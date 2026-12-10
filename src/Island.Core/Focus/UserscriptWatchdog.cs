namespace Island.Core.Focus;

/// <summary>Outcome of one watchdog evaluation against the last userscript heartbeat.</summary>
public enum UserscriptWatchdogDecision
{
    /// <summary>Nothing to do: not armed yet, not stale yet, no browsable page open, or already punished.</summary>
    None,

    /// <summary>The script was seen before, is now stale, and a browsable browser page is open: apply the punishment.</summary>
    Punish,
}

/// <summary>
/// Pure decision core of the Tampermonkey watchdog. The userscript pings a heartbeat every 30 s while any
/// browsable page is open; this class only remembers the last ping and decides, on the rare stale check,
/// whether the script has gone away. It is armed by the first heartbeat, so before the script is ever
/// installed nothing can punish, and it never punishes while no browsable page is open.
/// </summary>
public sealed class UserscriptWatchdog
{
    /// <summary>Silence after the last heartbeat that counts as "script gone" (the script pings every 30 s).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(180);

    /// <summary>How soon a deferred check (browser closed, or a race with a fresh ping) runs again.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private DateTimeOffset? _lastHeartbeatUtc;
    private bool _punished;

    public bool IsArmed
    {
        get { lock (_gate) return _lastHeartbeatUtc is not null; }
    }

    public bool IsPunished
    {
        get { lock (_gate) return _punished; }
    }

    public DateTimeOffset? LastHeartbeatUtc
    {
        get { lock (_gate) return _lastHeartbeatUtc; }
    }

    /// <summary>Records a heartbeat. Returns true when a punishment was active and is now cleared by it.</summary>
    public bool OnHeartbeat(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            bool wasPunished = _punished;
            _lastHeartbeatUtc = nowUtc;
            _punished = false;
            return wasPunished;
        }
    }

    /// <summary>
    /// Restores the punished state after an app restart (the persisted punishment outlives the process).
    /// Does not arm the watchdog by itself: only a real heartbeat re-arms the stale timing.
    /// </summary>
    public void MarkPunished(DateTimeOffset? lastHeartbeatUtc)
    {
        lock (_gate)
        {
            _punished = true;
            _lastHeartbeatUtc ??= lastHeartbeatUtc;
        }
    }

    /// <summary>
    /// One stale evaluation. Punishes exactly once per disappearance: the first evaluation that finds the
    /// script stale with a browsable page open flips the state, and later ones stay silent until a new
    /// heartbeat clears it.
    /// </summary>
    public UserscriptWatchdogDecision Evaluate(DateTimeOffset nowUtc, bool browsablePageOpen)
    {
        lock (_gate)
        {
            if (_lastHeartbeatUtc is null || _punished) return UserscriptWatchdogDecision.None;
            if (nowUtc - _lastHeartbeatUtc.Value < StaleAfter) return UserscriptWatchdogDecision.None;
            if (!browsablePageOpen) return UserscriptWatchdogDecision.None;
            _punished = true;
            return UserscriptWatchdogDecision.Punish;
        }
    }
}
