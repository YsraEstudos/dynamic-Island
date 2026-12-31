using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Island.Core.Abstractions;
using Island.Core.GameNotes;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Display;

/// <summary>
/// Reports whether the foreground window covers its whole monitor (a fullscreen game or video).
/// Driven by WinEvent hooks, plus a cheap re-check every <see cref="RecheckInterval"/>: a game that switches to exclusive
/// fullscreen or changes the display mode does not always raise a foreground or location event.
/// <para>
/// <see cref="Start"/> must run on a thread that pumps window messages (the WPF UI thread).
/// Out-of-context WinEvent callbacks are delivered through that thread's message queue.
/// </para>
/// </summary>
public sealed class FullscreenDetector : IDisplayService
{

    private static readonly Func<IReadOnlyList<string>> NoGameProcesses = () => Array.Empty<string>();

    /// <summary>Safety net between events. One check is a few Win32 calls on the foreground window.</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>Relaxed fallback re-check interval while running on battery.</summary>
    public static readonly TimeSpan BatteryRecheckInterval = TimeSpan.FromSeconds(10);

    private readonly ILogger<FullscreenDetector>? _logger;
    private readonly Func<IReadOnlyList<string>> _gameProcesses;
    private readonly object _gate = new();
    // Serializes whole evaluations: the hook (UI thread) and the re-check timer (thread pool) must not publish an older
    // result after a newer one.
    private readonly object _evaluateGate = new();
    // Rooted here for the lifetime of the instance; the OS keeps only a raw function pointer.
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private IntPtr _foregroundHook;
    private IntPtr _locationHook;
    private uint _locationHookPid;
    private Timer? _recheck;
    private bool _started;
    private bool _suspended;
    private bool _onBattery;
    private bool _disposed;
    private volatile bool _isFullscreen;
    private volatile bool _isGameFullscreen;
    // Last process name lookup. Location events repeat for the same window while it moves, and reading a process
    // name is far costlier than the rest of the check. Cleared on every foreground change.
    private uint _cachedPid;
    private string? _cachedName;

    /// <param name="gameProcesses">
    /// Returns the configured game process names. Read on every foreground change, so edits apply from the next change.
    /// </param>
    public FullscreenDetector(ILogger<FullscreenDetector>? logger = null,
        Func<IReadOnlyList<string>>? gameProcesses = null)
    {
        _logger = logger;
        _gameProcesses = gameProcesses ?? NoGameProcesses;
        _winEventProc = OnWinEvent;
    }

    public event EventHandler<bool>? FullscreenChanged;

    public bool IsFullscreenAppActive => _isFullscreen;

    /// <summary>
    /// True when the foreground fullscreen window belongs to a game process (anything fullscreen that is not a
    /// browser, editor, shell or everyday app). Games always hide the island, even with HideInFullscreen off.
    /// </summary>
    public bool IsGameFullscreenActive => _isGameFullscreen;

    /// <summary>
    /// The island's window. A fullscreen app on any other monitor does not cover the island, so it is ignored.
    /// Zero until the window exists, and then every monitor counts.
    /// </summary>
    public IntPtr OverlayWindow { get; set; }

    /// <summary>Installs the foreground hook and the per-process location hook. Idempotent.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
            if (_foregroundHook == IntPtr.Zero)
                _logger?.LogWarning("Could not install foreground WinEvent hook; fullscreen detection disabled.");
            RetargetLocationHookLocked();
            TimeSpan interval = _onBattery ? BatteryRecheckInterval : RecheckInterval;
            TimeSpan due = _suspended ? Timeout.InfiniteTimeSpan : interval;
            _recheck = new Timer(_ => RecheckSafely(), null, due, interval);
        }
        Evaluate();
    }

    /// <summary>Pauses the fallback recheck timer during session lock/suspend and slows it on battery.</summary>
    public void SetPowerState(bool suspended, bool onBattery)
    {
        bool shouldEvaluate = false;
        lock (_gate)
        {
            if (_disposed) return;
            bool wasSuspended = _suspended;
            _suspended = suspended;
            _onBattery = onBattery;

            if (_recheck is { } timer)
            {
                if (suspended)
                {
                    timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    TimeSpan interval = onBattery ? BatteryRecheckInterval : RecheckInterval;
                    timer.Change(interval, interval);
                }
            }

            shouldEvaluate = wasSuspended && !suspended;
        }

        if (shouldEvaluate) Evaluate();
    }

    private void RecheckSafely()
    {
        // Runs on a thread-pool timer: nothing may escape.
        try { Evaluate(); }
        catch (Exception ex) { _logger?.LogDebug(ex, "Periodic fullscreen check failed."); }
    }

    /// <summary>
    /// Recomputes fullscreen state for the current foreground window and raises
    /// <see cref="FullscreenChanged"/> only when it actually changed. Safe to call without <see cref="Start"/>.
    /// </summary>
    public bool Evaluate()
    {
        lock (_evaluateGate) return EvaluateSerialized();
    }

    private bool EvaluateSerialized()
    {
        if (_disposed) return _isFullscreen;

        bool fullscreen;
        bool isGame = false;
        try
        {
            (fullscreen, isGame) = EvaluateForeground();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Fullscreen evaluation failed; treating as not fullscreen.");
            fullscreen = false;
        }

        bool changed;
        lock (_gate)
        {
            // Disposed while the check ran: keep the state, but raise nothing.
            changed = !_disposed && (fullscreen != _isFullscreen || isGame != _isGameFullscreen);
            _isFullscreen = fullscreen;
            _isGameFullscreen = isGame;
        }

        if (changed)
        {
            // The only trace of why the island hid itself: without it a "the island vanished" report cannot be diagnosed.
            _logger?.LogInformation("Fullscreen on the island's monitor: {Fullscreen}, game: {Game}, process: {Process}",
                fullscreen, isGame, fullscreen ? _cachedName : null);
            RaiseFullscreenChanged(fullscreen);
        }
        return fullscreen;
    }

    private (bool Fullscreen, bool IsGame) EvaluateForeground()
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (false, false);

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return (false, false);   // our own overlay/settings windows

        if (IsShellWindow(hwnd)) return (false, false);
        if (NativeMethods.IsIconic(hwnd)) return (false, false);

        IntPtr overlay = OverlayWindow;
        if (overlay != IntPtr.Zero && !CoversOverlayMonitor(
                NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST),
                NativeMethods.MonitorFromWindow(overlay, NativeMethods.MONITOR_DEFAULTTONEAREST)))
            return (false, false);

        bool fullscreen;
        // Listed games count even in windowed mode, so this runs before the geometry test.
        if (IsListedGameForeground(pid)) fullscreen = true;
        // The shell reports D3D/exclusive fullscreen even when the window rect does not cover the monitor.
        else if (IsFullscreenNotificationState()) fullscreen = true;
        else
        {
            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
            fullscreen = IsFullscreenGeometry(style, WindowInspection.CoversMonitor(hwnd));
        }

        return (fullscreen, fullscreen && IsGameProcess(GetProcessName(pid)));
    }

    /// <summary>Whether a window on <paramref name="foregroundMonitor"/> can cover the island; unknown monitors count.</summary>
    internal static bool CoversOverlayMonitor(IntPtr foregroundMonitor, IntPtr overlayMonitor) =>
        foregroundMonitor == IntPtr.Zero || overlayMonitor == IntPtr.Zero || foregroundMonitor == overlayMonitor;

    /// <summary>
    /// A fullscreen window is a game unless its process is a known everyday app (browser, editor, player, shell).
    /// An unknown name (e.g. an elevated game) counts as a game so the island does not cover it.
    /// </summary>
    internal static bool IsGameProcess(string? processName) =>
        processName is null || !GameDetectionRules.IsIgnored(processName);

    /// <summary>
    /// A window covering its whole monitor is fullscreen, except an ordinary or custom-titlebar maximized window
    /// (it keeps a native frame: caption or resize frame) that covers the monitor only because the taskbar auto-hides.
    /// Borderless games and a browser's fullscreen video drop the native frame but often stay flagged as maximized,
    /// so the maximize flag alone must not exclude them.
    /// </summary>
    internal static bool IsFullscreenGeometry(long style, bool coversMonitor)
    {
        if (!coversMonitor) return false;
        bool maximized = (style & NativeMethods.WS_MAXIMIZE) != 0;
        bool hasNativeFrame = (style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION
            || (style & WsThickFrame) != 0;
        return !(maximized && hasNativeFrame);
    }

    /// <summary>WS_THICKFRAME: resize frame kept by ordinary and custom-titlebar (Electron/Chromium) maximized apps.</summary>
    private const long WsThickFrame = 0x00040000;

    private static bool IsShellWindow(IntPtr hwnd) => WindowInspection.IsShellWindow(hwnd);

    /// <summary>
    /// True when the foreground process is one of the configured games. Only the process name is compared;
    /// the window geometry is irrelevant.
    /// </summary>
    private bool IsListedGameForeground(uint pid)
    {
        IReadOnlyList<string>? games;
        try
        {
            games = _gameProcesses();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not read the game process list.");
            return false;
        }

        if (games is null || games.Count == 0) return false;   // no process lookup when nothing is configured

        string? processName = GetProcessName(pid);
        return processName is not null && MatchesGameList(processName, games);
    }

    private string? GetProcessName(uint pid)
    {
        lock (_gate)
        {
            if (pid == _cachedPid) return _cachedName;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            string name = process.ProcessName;
            lock (_gate)
            {
                _cachedPid = pid;
                _cachedName = name;
            }
            return name;
        }
        catch (Exception ex)
        {
            // Process exited, or access denied (e.g. an elevated game while Island runs unelevated).
            _logger?.LogDebug(ex, "Could not read the foreground process name.");
            return null;
        }
    }

    /// <summary>
    /// True when the shell reports an exclusive Direct3D fullscreen app (a game). QUNS_BUSY and QUNS_PRESENTATION_MODE
    /// are not counted: they are system-wide, so they would hide the island for a fullscreen app on another monitor.
    /// Any failure yields false.
    /// </summary>
    private bool IsFullscreenNotificationState() => WindowInspection.IsExclusiveFullscreen();

    /// <summary>
    /// Case-insensitive exact match of a process name against the configured list. The ".exe" suffix and
    /// surrounding spaces are ignored on both sides. An empty list never matches.
    /// </summary>
    internal static bool MatchesGameList(string processName, IReadOnlyList<string> games)
    {
        if (string.IsNullOrWhiteSpace(processName) || games is null || games.Count == 0) return false;

        string target = NormalizeProcessName(processName);
        foreach (string game in games)
        {
            if (game is null) continue;
            if (NormalizeProcessName(game).Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string NormalizeProcessName(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4].TrimEnd();
        return trimmed;
    }

    /// <summary>
    /// Keeps the location hook scoped to the foreground window's process. A global location hook would
    /// receive events from every window on the system.
    /// </summary>
    private void RetargetLocationHookLocked()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint pid = 0;
        if (fg != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(fg, out pid);

        if (pid == _locationHookPid && _locationHook != IntPtr.Zero) return;

        if (_locationHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }
        _locationHookPid = pid;
        if (pid == 0) return;

        _locationHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _winEventProc, pid, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // Exceptions must not escape into the native callback.
        try
        {
            if (_disposed) return;

            if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
            {
                lock (_gate)
                {
                    _cachedPid = 0;
                    RetargetLocationHookLocked();
                }
                Evaluate();
            }
            else if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
            {
                if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF) return;
                if (hwnd != NativeMethods.GetForegroundWindow()) return;
                Evaluate();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "WinEvent callback failed.");
        }
    }

    private void RaiseFullscreenChanged(bool fullscreen)
    {
        try
        {
            FullscreenChanged?.Invoke(this, fullscreen);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "FullscreenChanged handler threw.");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recheck?.Dispose();
            _recheck = null;
            if (_foregroundHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_foregroundHook);
            if (_locationHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_locationHook);
            _foregroundHook = IntPtr.Zero;
            _locationHook = IntPtr.Zero;
        }
    }
}
