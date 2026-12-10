namespace Island.Core.Focus;

/// <summary>Outcome of one watchdog evaluation against the last userscript heartbeats.</summary>
public enum UserscriptWatchdogDecision
{
    /// <summary>Nothing to do: not armed yet, nothing stale yet, the stale source's browser has no
    /// browsable page open, or already punished.</summary>
    None,

    /// <summary>One identified script instance was seen before, is now stale, and its browser has a
    /// browsable page open: apply the punishment for that instance.</summary>
    Punish,
}

/// <summary>
/// Pure decision core of the Tampermonkey watchdog, tracked <b>per script instance</b>. The userscript
/// identifies its browser/installation in every heartbeat (e.g. <c>edge-x7k2…</c>), and each instance is
/// judged on its own: one browser going silent punishes even while another browser keeps pinging, and a
/// heartbeat from a different instance does not lift that punishment — only the punished instance coming
/// back does. Scripts too old to identify use the legacy empty source, judged against any open page.
/// An instance only exists after its first heartbeat, so nothing can punish before a script ran once,
/// and an instance whose browser is completely closed never punishes by itself.
/// </summary>
public sealed class UserscriptWatchdog
{
    /// <summary>Silence after an instance's last heartbeat that counts as "script gone" (it pings every 30 s).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(180);

    /// <summary>How soon a deferred check (browser closed, or a race with a fresh ping) runs again.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastBySource = new(StringComparer.Ordinal);
    private bool _punished;
    private string? _punishedSource;

    /// <summary>Normalizes a heartbeat source key: trimmed, lower-case, letters/digits/dashes only; anything else is legacy ("").</summary>
    public static string NormalizeSource(string? source)
    {
        string value = (source ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0 || value.Length > 64) return string.Empty;
        return value.All(c => char.IsLetterOrDigit(c) || c == '-') ? value : string.Empty;
    }

    public bool IsArmed
    {
        get { lock (_gate) return _lastBySource.Count > 0; }
    }

    public bool IsPunished
    {
        get { lock (_gate) return _punished; }
    }

    /// <summary>The instance whose disappearance caused the current punishment, if any.</summary>
    public string? PunishedSource
    {
        get { lock (_gate) return _punishedSource; }
    }

    public DateTimeOffset? LastHeartbeatUtc
    {
        get
        {
            lock (_gate) return _lastBySource.Count == 0 ? null : _lastBySource.Values.Max();
        }
    }

    /// <summary>When the oldest known instance turns stale — the moment the next evaluation is due,
    /// however fresh the other instances still are.</summary>
    public DateTimeOffset? NextStaleCheckUtc
    {
        get
        {
            lock (_gate) return _lastBySource.Count == 0 ? null : _lastBySource.Values.Min() + StaleAfter;
        }
    }

    /// <summary>
    /// Records a heartbeat from <paramref name="source"/> (null = legacy unidentified script).
    /// Returns true when this heartbeat lifts an active punishment — only for the punished instance
    /// (a legacy punishment is lifted by any heartbeat).
    /// </summary>
    public bool OnHeartbeat(DateTimeOffset nowUtc, string? source = null)
    {
        string key = NormalizeSource(source);
        lock (_gate)
        {
            _lastBySource[key] = nowUtc;
            if (!_punished) return false;
            if (_punishedSource is string punished && punished.Length > 0 && punished != key) return false;
            _punished = false;
            _punishedSource = null;
            return true;
        }
    }

    /// <summary>
    /// Restores the punished state after an app restart (the persisted punishment outlives the process).
    /// Does not arm the watchdog by itself: only a real heartbeat re-arms the stale timing.
    /// </summary>
    public void MarkPunished(DateTimeOffset? lastHeartbeatUtc, string? source = null)
    {
        lock (_gate)
        {
            _punished = true;
            _punishedSource = NormalizeSource(source);
            if (lastHeartbeatUtc is { } last && !_lastBySource.ContainsKey(_punishedSource))
            {
                _lastBySource[_punishedSource] = last;
            }
        }
    }

    /// <summary>
    /// One stale evaluation across all known instances, oldest first. The first stale instance whose
    /// browser currently has a browsable page open (<paramref name="isSourceBrowsable"/>) punishes;
    /// <paramref name="staleSource"/> then names that instance. Punishes exactly once per disappearance:
    /// later evaluations stay silent until the punished instance's heartbeat clears it.
    /// </summary>
    public UserscriptWatchdogDecision Evaluate(DateTimeOffset nowUtc, Func<string, bool> isSourceBrowsable, out string staleSource)
    {
        ArgumentNullException.ThrowIfNull(isSourceBrowsable);
        staleSource = string.Empty;

        List<KeyValuePair<string, DateTimeOffset>> stale;
        lock (_gate)
        {
            if (_punished || _lastBySource.Count == 0) return UserscriptWatchdogDecision.None;
            stale = _lastBySource
                .Where(pair => nowUtc - pair.Value >= StaleAfter)
                .OrderBy(pair => pair.Value)
                .ToList();
            if (stale.Count == 0) return UserscriptWatchdogDecision.None;
        }

        foreach (KeyValuePair<string, DateTimeOffset> candidate in stale)
        {
            bool browsable;
            try { browsable = isSourceBrowsable(candidate.Key); }
            catch (Exception) { browsable = false; }

            if (!browsable) continue;

            lock (_gate)
            {
                // Revalidate: a heartbeat may have landed while the browsable check ran.
                if (_punished) return UserscriptWatchdogDecision.None;
                if (!_lastBySource.TryGetValue(candidate.Key, out DateTimeOffset latest)) continue;
                if (nowUtc - latest < StaleAfter) continue;
                _punished = true;
                _punishedSource = candidate.Key;
                staleSource = candidate.Key;
                return UserscriptWatchdogDecision.Punish;
            }
        }

        return UserscriptWatchdogDecision.None;
    }
}
