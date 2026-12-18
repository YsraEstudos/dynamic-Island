using Island.Core.Abstractions;
using Island.Core.Mental;
using Island.Core.Pomodoro;
using Island.Windows.Focus;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Mental;

/// <summary>
/// Event-driven enforcement of the Mental rules inside Dynamic Island with <b>zero idle polling</b>:
/// <list type="bullet">
/// <item>Uses WinEvent hooks (<c>EVENT_SYSTEM_FOREGROUND</c> + <c>EVENT_OBJECT_NAMECHANGE</c>) — 0% CPU when not
/// interacting with a browser.</item>
/// <item>Closes any browser window showing adult content immediately via <c>WM_CLOSE</c>.</item>
/// <item>Closes any browser window showing Twitter/X immediately when <see cref="MentalTracker.SecondsRemaining"/> is 0.</item>
/// <item>Runs a 1 s countdown timer <i>only while</i> a browser window showing Twitter/X is actively in the foreground
/// (and only as a fallback when the browser extension has not reported recently). Stops the instant you leave Twitter/X.</item>
/// <item>Schedules a single one-shot timer for the 2-minute Desespero expiration instead of polling.</item>
/// </list>
/// <para>
/// <see cref="Start"/> must be called on a thread that pumps window messages (the WPF UI thread).
/// </para>
/// </summary>
public sealed class MentalWindowEnforcer : IDisposable
{
    private static readonly TimeSpan TwitterTickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ExtensionFreshness = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan CloseCooldown = TimeSpan.FromSeconds(2);

    private readonly MentalTracker _tracker;
    private readonly IIslandScheduler _scheduler;
    private readonly ILogger<MentalWindowEnforcer>? _log;
    private readonly BrowserTitleReader _browserTitles;
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly object _gate = new();

    private IntPtr _foregroundHook;
    private IntPtr _nameChangeHook;
    private IntPtr _activeTwitterHwnd;
    private IDisposable? _twitterTimer;
    private IDisposable? _despairTimer;
    private IntPtr _lastClosedHwnd;
    private DateTimeOffset _lastClosedAt;
    private bool _started;
    private bool _disposed;

    public MentalWindowEnforcer(
        MentalTracker tracker,
        IIslandScheduler scheduler,
        ILogger<MentalWindowEnforcer>? log = null)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _log = log;
        _browserTitles = new BrowserTitleReader(NativeMethods.GetBrowserClientTitle, OnBrowserTitleRead, log);
        _winEventProc = OnWinEvent;
    }

    public event Action<string>? WindowClosed;

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;

            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
            _nameChangeHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_NAMECHANGE, NativeMethods.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

            _tracker.Changed += OnTrackerChanged;
            ScheduleDespairOneShotLocked(_tracker.Snapshot);
        }

        // Catch already-open browser on startup without waiting for a focus change.
        EvaluateWindow(NativeMethods.GetForegroundWindow());
    }

    private void OnTrackerChanged(MentalStateSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposed) return;
            ScheduleDespairOneShotLocked(snapshot);
        }

        // If balance just hit 0 while Twitter/X is active in foreground, close it immediately.
        if (snapshot.SecondsRemaining <= 0)
        {
            IntPtr twitterHwnd;
            lock (_gate) twitterHwnd = _activeTwitterHwnd;
            if (twitterHwnd != IntPtr.Zero && twitterHwnd == NativeMethods.GetForegroundWindow())
            {
                StopTwitterTimer();
                CloseBrowserWindow(twitterHwnd, "Twitter/X", DateTimeOffset.UtcNow);
            }
        }
    }

    private void ScheduleDespairOneShotLocked(MentalStateSnapshot snapshot)
    {
        _despairTimer?.Dispose();
        _despairTimer = null;

        if (!snapshot.Despair.Active || snapshot.Despair.PenalizedForRun) return;
        if (!DateTimeOffset.TryParse(snapshot.Despair.EndsAt, out var endsAt)) return;

        TimeSpan remaining = endsAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _despairTimer = _scheduler.Schedule(TimeSpan.Zero, () => _tracker.CheckDespairExpired());
            return;
        }

        _despairTimer = _scheduler.Schedule(remaining, () => _tracker.CheckDespairExpired());
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        try
        {
            if (_disposed || hwnd == IntPtr.Zero) return;

            if (eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
            {
                if (!ForegroundSiteGuard.IsBrowserTitleChange(idObject, idChild)) return;
                if (hwnd != NativeMethods.GetForegroundWindow()) return;
            }

            EvaluateWindow(hwnd);
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Mental WinEvent callback failed.");
        }
    }

    private void EvaluateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            StopTwitterTimer();
            return;
        }

        var identity = ForegroundSiteGuard.IdentifyWindow(hwnd);
        if (!BlockedSites.IsBrowserWindow(identity))
        {
            StopTwitterTimer();
            return;
        }

        string title = NativeMethods.GetWindowTitle(hwnd);
        var site = BlockedSites.Find(title);
        if (site is not null)
        {
            HandleMatchedSite(hwnd, site, DateTimeOffset.UtcNow);
            return;
        }

        // Window may be renamed (Edge/Chrome); read accessible client title off the UI thread.
        _browserTitles.Queue(hwnd, SynchronizationContext.Current);
    }

    private void OnBrowserTitleRead(IntPtr hwnd, string? browserTitle)
    {
        if (_disposed || hwnd != NativeMethods.GetForegroundWindow()) return;
        var site = BlockedSites.Find(browserTitle);
        if (site is null)
        {
            StopTwitterTimer();
            return;
        }

        HandleMatchedSite(hwnd, site, DateTimeOffset.UtcNow);
    }

    private void HandleMatchedSite(IntPtr hwnd, BlockedSite site, DateTimeOffset now)
    {
        if (site.IsAdult)
        {
            StopTwitterTimer();
            CloseBrowserWindow(hwnd, BlockedSites.DisplayName(site.Name), now);
            return;
        }

        if (!string.Equals(site.Name, "Twitter/X", StringComparison.OrdinalIgnoreCase))
        {
            StopTwitterTimer();
            return;
        }

        if (_tracker.SecondsRemaining <= 0)
        {
            StopTwitterTimer();
            CloseBrowserWindow(hwnd, "Twitter/X", now);
            return;
        }

        StartTwitterTimer(hwnd);
    }

    private void StartTwitterTimer(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _activeTwitterHwnd = hwnd;
            if (_twitterTimer is not null) return;
            _twitterTimer = _scheduler.Schedule(TwitterTickInterval, OnTwitterTick);
        }
    }

    private void StopTwitterTimer()
    {
        lock (_gate)
        {
            _activeTwitterHwnd = IntPtr.Zero;
            _twitterTimer?.Dispose();
            _twitterTimer = null;
        }
    }

    private void OnTwitterTick()
    {
        try
        {
            IntPtr hwnd;
            lock (_gate)
            {
                if (_disposed) return;
                _twitterTimer = null;
                hwnd = _activeTwitterHwnd;
            }

            if (hwnd == IntPtr.Zero || hwnd != NativeMethods.GetForegroundWindow())
            {
                StopTwitterTimer();
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (_tracker.SecondsRemaining <= 0)
            {
                StopTwitterTimer();
                CloseBrowserWindow(hwnd, "Twitter/X", now);
                return;
            }

            if (!_tracker.ExtensionReportedRecently(now, ExtensionFreshness))
            {
                var next = _tracker.ConsumeTwitterSeconds(1, source: "island-watchdog", now: now);
                if (next.SecondsRemaining <= 0)
                {
                    StopTwitterTimer();
                    CloseBrowserWindow(hwnd, "Twitter/X", now);
                    return;
                }
            }

            lock (_gate)
            {
                if (!_disposed && _activeTwitterHwnd == hwnd)
                    _twitterTimer = _scheduler.Schedule(TwitterTickInterval, OnTwitterTick);
            }
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Mental Twitter fallback tick failed.");
        }
    }

    private void CloseBrowserWindow(IntPtr hwnd, string label, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_lastClosedHwnd == hwnd && (now - _lastClosedAt) < CloseCooldown) return;
            _lastClosedHwnd = hwnd;
            _lastClosedAt = now;
        }

        if (NativeMethods.PostMessageW(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
        {
            _log?.LogInformation("Closed {Label} browser window via WM_CLOSE (Mental enforcer).", label);
            try { WindowClosed?.Invoke(label); }
            catch (Exception ex) { _log?.LogDebug(ex, "WindowClosed handler threw."); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _tracker.Changed -= OnTrackerChanged;
            _browserTitles.Cancel();
            _twitterTimer?.Dispose();
            _twitterTimer = null;
            _despairTimer?.Dispose();
            _despairTimer = null;
            _activeTwitterHwnd = IntPtr.Zero;
            if (_foregroundHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_foregroundHook);
            if (_nameChangeHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_nameChangeHook);
            _foregroundHook = IntPtr.Zero;
            _nameChangeHook = IntPtr.Zero;
        }
    }
}
