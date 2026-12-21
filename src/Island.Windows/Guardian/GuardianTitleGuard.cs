using Island.Core.Pomodoro;
using Island.Windows.Focus;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Guardian;

/// <summary>
/// The title guard of the guardian process: it minimizes a browser window whose caption names a blocked site, using the
/// same <see cref="BlockedSites"/> rules and <see cref="ForegroundSiteGuard.ShouldBlock(string?, string?, SiteGuardMode, out string?)"/>
/// decision as the island, but without UI Automation: only the native window title is read, so it works with the island
/// dead and adds no dependency on the accessibility stack.
/// <para>
/// Hooks are installed on a dedicated message-loop thread (<see cref="MessageWindowThread"/>) because
/// <c>WINEVENT_OUTOFCONTEXT</c> callbacks are delivered through the installing thread's message queue. The GUI process
/// is hidden and never creates a window of its own.
/// </para>
/// </summary>
public sealed class GuardianTitleGuard : IDisposable
{
    private readonly ILogger? _log;
    private readonly MessageWindowThread _thread;
    private readonly Func<uint, IntPtr> _attachHook;
    private readonly Action<IntPtr> _detachHook;
    // Rooted here for the lifetime of the instance; the OS keeps only a raw function pointer.
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly object _gate = new();
    private IntPtr _foregroundHook;
    private IntPtr _nameChangeHook;
    private volatile SiteGuardMode _mode;
    private volatile bool _hooksReady;
    private bool _started;
    private bool _disposed;

    public GuardianTitleGuard(ILogger? log = null) : this(log, attachHook: null, detachHook: null, threadFactory: null)
    {
    }

    internal GuardianTitleGuard(ILogger? log, Func<uint, IntPtr>? attachHook, Action<IntPtr>? detachHook,
        Func<MessageWindowThread>? threadFactory = null)
    {
        _log = log;
        _winEventProc = OnWinEvent;
        _attachHook = attachHook ?? (eventType => NativeMethods.SetWinEventHook(
            eventType, eventType, IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT));
        _detachHook = detachHook ?? (hook => NativeMethods.UnhookWinEvent(hook));
        _thread = threadFactory?.Invoke() ?? new MessageWindowThread("GuardianTitles", onMessage: null, log);
    }

    /// <summary>True when both the foreground and the name-change hooks are installed.</summary>
    internal bool HooksReady => _hooksReady;

    /// <summary>
    /// Sets what is blocked. <see cref="SiteGuardMode.Off"/> removes the hooks; any other mode installs them and checks
    /// the window already in front (the user may be on a blocked site when the guard starts). Idempotent and thread-safe.
    /// </summary>
    public void SetMode(SiteGuardMode mode)
    {
        if (_disposed) return;

        if (!_started)
        {
            if (mode == SiteGuardMode.Off) return;
            if (!_thread.Start())
            {
                _log?.LogWarning("Guardian title guard thread did not start; only the island relaunch will run.");
                return;
            }
            _started = true;
        }

        bool install;
        bool remove;
        bool retry;
        lock (_gate)
        {
            if (_disposed) return;
            if (_mode == mode)
            {
                install = false;
                remove = false;
                retry = mode != SiteGuardMode.Off && !_hooksReady;
            }
            else
            {
                bool wasOff = _mode == SiteGuardMode.Off;
                _mode = mode;
                install = wasOff && mode != SiteGuardMode.Off;
                remove = !wasOff && mode == SiteGuardMode.Off;
                retry = !wasOff && mode != SiteGuardMode.Off && !_hooksReady;
            }
        }

        if (install || retry)
        {
            if (!_thread.Invoke(InstallHooks))
                _log?.LogWarning("Guardian could not install all its browser title hooks; blocked sites may stay open.");
            if (install)
            {
                // The user may be on a blocked page at the exact moment the island dies.
                EvaluateForeground();
            }
        }
        else if (remove)
        {
            _thread.Invoke(RemoveHooks);
        }
    }

    /// <summary>Checks the window in front now. Safe from any thread; used once per guardian poll to cover missed events.</summary>
    public void EvaluateForeground()
    {
        if (_mode == SiteGuardMode.Off) return;
        if (!_hooksReady && _started && !_disposed)
        {
            // A previous hook install failed partially (for example only the name-change hook failed). Retry the
            // missing hook on the poll so tab switches are not left unguarded forever.
            _thread.Invoke(InstallHooks);
        }
        try
        {
            Evaluate(NativeMethods.GetForegroundWindow());
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Guardian browser title check failed");
        }
    }

    private bool InstallHooks()
    {
        if (_disposed) return false;
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = TryAttach(NativeMethods.EVENT_SYSTEM_FOREGROUND);
            if (_foregroundHook == IntPtr.Zero)
                _log?.LogWarning("Guardian could not install the foreground browser title hook.");
        }
        // Tab switches change the browser caption without changing the foreground window.
        if (_nameChangeHook == IntPtr.Zero)
        {
            _nameChangeHook = TryAttach(NativeMethods.EVENT_OBJECT_NAMECHANGE);
            if (_nameChangeHook == IntPtr.Zero)
                _log?.LogWarning("Guardian could not install the tab-change browser title hook.");
        }
        _hooksReady = _foregroundHook != IntPtr.Zero && _nameChangeHook != IntPtr.Zero;
        return _hooksReady;
    }

    private IntPtr TryAttach(uint eventType)
    {
        try { return _attachHook(eventType); }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Guardian title hook installation failed.");
            return IntPtr.Zero;
        }
    }

    private bool RemoveHooks()
    {
        if (_foregroundHook != IntPtr.Zero) TryDetach(_foregroundHook);
        if (_nameChangeHook != IntPtr.Zero) TryDetach(_nameChangeHook);
        _foregroundHook = IntPtr.Zero;
        _nameChangeHook = IntPtr.Zero;
        _hooksReady = false;
        return true;
    }

    private void TryDetach(IntPtr hook)
    {
        try { _detachHook(hook); }
        catch (Exception ex) { _log?.LogDebug(ex, "Guardian title hook removal failed."); }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint dwEventThread, uint dwmsEventTime)
    {
        // Native callback: nothing may escape from here.
        try
        {
            if (_mode == SiteGuardMode.Off || hwnd == IntPtr.Zero) return;

            if (eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
            {
                // Without UI Automation only the window caption is read, so client-object events are of no use.
                if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF) return;
                if (hwnd != NativeMethods.GetForegroundWindow()) return;
            }

            Evaluate(hwnd);
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Guardian browser title check failed");
        }
    }

    private void Evaluate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        string title = NativeMethods.GetWindowTitle(hwnd);
        BrowserWindowIdentity window = ForegroundSiteGuard.IdentifyWindow(hwnd);
        if (!ForegroundSiteGuard.ShouldBlock(window, title, browserTitle: null, _mode, out string? siteName)) return;

        NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_MINIMIZE);
        _log?.LogInformation("Guardian minimized a {Site} browser window while the island was down", siteName);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _mode = SiteGuardMode.Off;
        }

        if (_started)
        {
            _thread.Invoke(RemoveHooks);
            _thread.Dispose();
        }
    }
}
