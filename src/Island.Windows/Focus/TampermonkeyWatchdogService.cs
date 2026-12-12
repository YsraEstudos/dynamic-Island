using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Island.Core.Abstractions;
using Island.Core.Focus;
using Island.Core.Pomodoro;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Focus;

/// <summary>
/// Watches the Tampermonkey userscript's liveness through a tiny loopback heartbeat and punishes its
/// removal (master mute + inverted colors) until the script comes back.
///
/// Cost is deliberately near zero: a raw <see cref="TcpListener"/> on 127.0.0.1 that only wakes when a
/// ping arrives (one small request per page every 30 s), and a single scheduled stale check armed by each
/// ping. There is no polling timer; the 60 s recheck only runs while a stale script is being deferred
/// because no browsable page is open. The watchdog is armed by the first heartbeat, so it can never punish
/// before the script was installed. Heartbeats are tracked per script instance (the script names its
/// browser/installation in each ping): one instance going silent punishes even if another keeps pinging,
/// provided that instance's own browser still has a browsable page open.
/// </summary>
public sealed class TampermonkeyWatchdogService : IDisposable
{
    /// <summary>Loopback port shared with the userscript. Keep in sync with dynamic-island-guard.user.js.</summary>
    public const int Port = 31737;

    /// <summary>Heartbeat token shared with the userscript. Keep in sync with dynamic-island-guard.user.js.</summary>
    public const string Token = "dynamic-island-guard-v1-9f27c4b8";

    // Real top-level browsers only: embedded WebView2/Electron hosts must not count as "a browser is open".
    private static readonly HashSet<string> TopLevelBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "chromium",
        "iexplore", "zen", "librewolf", "waterfox", "thorium",
    };

    private static readonly string[] PrivilegedTitlePrefixes =
    [
        "about:blank", "Nova guia", "New Tab", "New Page", "Configurações", "Settings",
        "Extensões", "Extensions", "Complementos", "Add-ons",
    ];

    private readonly IVolumeService _volume;
    private readonly IColorFilterService _colorFilters;
    private readonly IIslandScheduler _scheduler;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, bool> _hasBrowsablePageForSource;
    private readonly ITampermonkeyWatchdogStore? _store;
    private readonly ILogger<TampermonkeyWatchdogService>? _log;

    private readonly UserscriptWatchdog _core = new();
    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private IDisposable? _scheduledCheck;
    private TampermonkeyWatchdogState? _punishment;
    private bool _started;
    private bool _disposed;

    public TampermonkeyWatchdogService(
        IVolumeService volume,
        IColorFilterService colorFilters,
        IIslandScheduler scheduler,
        Func<DateTimeOffset>? clock = null,
        Func<string, bool>? hasBrowsablePageForSource = null,
        ITampermonkeyWatchdogStore? store = null,
        ILogger<TampermonkeyWatchdogService>? log = null)
    {
        _volume = volume ?? throw new ArgumentNullException(nameof(volume));
        _colorFilters = colorFilters ?? throw new ArgumentNullException(nameof(colorFilters));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _hasBrowsablePageForSource = hasBrowsablePageForSource ?? DefaultHasBrowsablePageForSource;
        _store = store;
        _log = log;
    }

    /// <summary>Raised once when the punishment is applied (script seen before, now gone, browser open).</summary>
    public event Action? ScriptMissing;

    public bool IsArmed => _core.IsArmed;

    public bool IsPunished => _core.IsPunished;

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
        }

        // A punishment persisted by a previous run outlives the process: re-apply it now.
        TampermonkeyWatchdogState? persisted = _store?.Load();
        if (persisted is not null)
        {
            _core.MarkPunished(persisted.LastHeartbeatUtc, persisted.Source);
            lock (_gate) _punishment = persisted;
            _log?.LogWarning("Re-applying the persisted Tampermonkey punishment (source {Source}) from a previous run.", persisted.Source);
            ApplyPunishmentEffects(persisted);
        }

        try
        {
            _stop = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _ = AcceptLoopAsync(_stop.Token);
            _log?.LogInformation("Tampermonkey watchdog listening on 127.0.0.1:{Port}.", Port);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _log?.LogWarning(ex, "Tampermonkey watchdog could not listen on 127.0.0.1:{Port}; heartbeats will not arrive.", Port);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                _log?.LogDebug(ex, "Tampermonkey watchdog accept failed.");
                break;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[4096];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token);
                    if (read == 0) break;
                    total += read;
                    if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n")) break;
                }

                string request = Encoding.ASCII.GetString(buffer, 0, total);
                bool valid = IsValidHeartbeat(request);
                string response = valid
                    ? "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);

                if (valid)
                {
                    TryGetSource(request, out string source);
                    OnHeartbeatReceived(source);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                _log?.LogDebug(ex, "Tampermonkey watchdog heartbeat failed.");
            }
        }
    }

    internal static bool IsValidHeartbeat(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return false;
        string firstLine = request.Split('\n')[0].Trim();
        string[] parts = firstLine.Split(' ');
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.Ordinal)) return false;
        string target = parts[1];
        return target.StartsWith("/heartbeat?", StringComparison.Ordinal)
            && target.Contains($"k={Token}", StringComparison.Ordinal);
    }

    /// <summary>Extracts the script-instance source (<c>src=</c>) from a heartbeat request; "" for legacy scripts that send none.</summary>
    internal static bool TryGetSource(string? request, out string source)
    {
        source = string.Empty;
        if (string.IsNullOrWhiteSpace(request)) return false;
        string firstLine = request.Split('\n')[0].Trim();
        string[] parts = firstLine.Split(' ');
        if (parts.Length < 2) return false;
        string target = parts[1];
        int queryStart = target.IndexOf('?');
        if (queryStart < 0) return false;
        foreach (string pair in target[(queryStart + 1)..].Split('&'))
        {
            if (!pair.StartsWith("src=", StringComparison.Ordinal)) continue;
            string raw = Uri.UnescapeDataString(pair["src=".Length..]);
            source = UserscriptWatchdog.NormalizeSource(raw);
            return source.Length > 0;
        }
        return false;
    }

    // Internal (not private) so tests can drive heartbeats without binding the real loopback port.
    internal void OnHeartbeatReceived(string? source = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
        }

        bool wasPunished = _core.OnHeartbeat(_clock(), source);
        ScheduleStaleCheck();
        if (wasPunished) RestorePunishment();
    }

    // Arms the single stale check for the earliest moment any known instance turns stale —
    // a fresh ping from another instance must not push that moment out.
    private void ScheduleStaleCheck()
    {
        DateTimeOffset? next = _core.NextStaleCheckUtc;
        if (next is null) return;
        TimeSpan delay = next.Value - _clock();
        ScheduleStaleCheck(delay < TimeSpan.Zero ? TimeSpan.Zero : delay);
    }

    private void ScheduleStaleCheck(TimeSpan delay)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _scheduledCheck?.Dispose();
            _scheduledCheck = _scheduler.Schedule(delay, OnStaleCheck);
        }
    }

    private void OnStaleCheck()
    {
        lock (_gate)
        {
            _scheduledCheck?.Dispose();
            _scheduledCheck = null;
            if (_disposed) return;
        }

        bool BrowsableForSource(string source)
        {
            try { return _hasBrowsablePageForSource(source); }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "Tampermonkey watchdog could not check for an open page in source {Source}; not punishing it.", source);
                return false;
            }
        }

        if (_core.Evaluate(_clock(), BrowsableForSource, out string staleSource) == UserscriptWatchdogDecision.Punish)
        {
            var state = new TampermonkeyWatchdogState(
                PreviousMuted: _volume.Current.IsMuted,
                PreviousColorFilter: _colorFilters.GetState(),
                LastHeartbeatUtc: _core.LastHeartbeatUtc,
                Source: staleSource);
            lock (_gate) _punishment = state;
            _store?.Save(state);
            _log?.LogWarning("Tampermonkey heartbeat stale for source {Source} with a page open in its browser; applying the punishment (mute + inverted colors).", staleSource.Length == 0 ? "(legacy)" : staleSource);
            ApplyPunishmentEffects(state);
            try { ScriptMissing?.Invoke(); }
            catch (Exception ex) { _log?.LogDebug(ex, "ScriptMissing handler threw."); }
            return;
        }

        // Browser closed (or a fresh ping raced us): defer briefly instead of polling. This cadence only
        // exists while armed, unpunished, and past one scheduled check — never in steady state.
        if (_core.IsArmed && !_core.IsPunished) ScheduleStaleCheck(UserscriptWatchdog.RecheckAfter);
    }

    private void ApplyPunishmentEffects(TampermonkeyWatchdogState state)
    {
        try { _volume.SetMuted(true); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not mute the master volume for the Tampermonkey punishment."); }
        try { _colorFilters.ApplyInverted(); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not invert the colors for the Tampermonkey punishment."); }
    }

    private void RestorePunishment()
    {
        TampermonkeyWatchdogState? state;
        lock (_gate)
        {
            state = _punishment;
            _punishment = null;
        }
        _store?.Clear();

        if (state is null)
        {
            // Punished without a captured state should not happen; unmuting is the safe partial restore.
            try { _volume.SetMuted(false); } catch (Exception ex) { _log?.LogWarning(ex, "Could not unmute after the Tampermonkey punishment."); }
            return;
        }

        try { _volume.SetMuted(state.PreviousMuted); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not restore the master mute state."); }
        try { _colorFilters.Restore(state.PreviousColorFilter); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not restore the color filter state."); }
        _log?.LogInformation("Tampermonkey heartbeat is back for source {Source}; punishment lifted and previous sound/color settings restored.", state.Source.Length == 0 ? "(legacy)" : state.Source);
    }

    /// <summary>
    /// True only when a top-level browser window shows a normal web page, in any browser.
    /// New-tab, blank, browser-settings and extensions pages do not count: no userscript can run
    /// there, so they must never punish by themselves.
    /// </summary>
    internal static bool DefaultHasBrowsablePage() => HasBrowsablePage(TopLevelBrowsers);

    /// <summary>
    /// The same check restricted to one heartbeat source's browser (<c>edge-…</c> → msedge,
    /// <c>chrome-…</c> → chrome, …). A source whose browser is completely closed never punishes;
    /// legacy/unknown sources fall back to any browser having a browsable page.
    /// </summary>
    internal static bool DefaultHasBrowsablePageForSource(string? source)
    {
        string browser = UserscriptWatchdog.NormalizeSource(source).Split('-')[0];
        HashSet<string>? processes = browser switch
        {
            "edge" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "msedge" },
            "chrome" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome" },
            "firefox" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "firefox" },
            "opera" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "opera", "opera_gx" },
            _ => null,
        };
        return processes is null ? DefaultHasBrowsablePage() : HasBrowsablePage(processes);
    }

    internal static bool HasBrowsablePage(HashSet<string> browsers)
    {
        bool hasPage = false;
        NativeMethods.EnumWindows((window, _) =>
        {
            if (!NativeMethods.IsWindowVisible(window) || NativeMethods.IsIconic(window)) return true;
            if (NativeMethods.GetWindowThreadProcessId(window, out uint processId) == 0) return true;

            try
            {
                using var process = Process.GetProcessById((int)processId);
                if (!browsers.Contains(process.ProcessName)) return true;
                // A minimized window keeps its title. Verify its state again after reading it.
                if (IsPrivilegedBrowserTitle(NativeMethods.GetWindowTitle(window))
                    || !NativeMethods.IsWindowVisible(window) || NativeMethods.IsIconic(window)) return true;

                hasPage = true;
                return false;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The window or its process disappeared or could not be read; keep looking.
                return true;
            }
        }, IntPtr.Zero);
        return hasPage;
    }

    internal static bool IsPrivilegedBrowserTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        string trimmed = title.Trim();
        return PrivilegedTitlePrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _scheduledCheck?.Dispose();
            _scheduledCheck = null;
        }

        try { _stop?.Cancel(); } catch (ObjectDisposedException) { }
        try { _listener?.Stop(); } catch (Exception) { /* already stopped */ }
        _stop?.Dispose();
        // Deliberately no restore here: a persisted punishment must survive the process so closing the
        // island cannot be used to escape it. Only a heartbeat (or a manual fix) lifts it.
    }
}
