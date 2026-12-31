using Island.Core.Abstractions;
using Island.Core.Focus;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Focus;

/// <summary>
/// Checks every <see cref="Interval"/> that the blocking extension is installed and enabled in every Edge and Chrome
/// profile. While any profile lacks it (disabled or removed), Windows audio stays muted and the colors stay inverted;
/// a manual unmute or filter change is undone on the next check. When every profile has it again, the sound and
/// colors captured before the punishment are restored. The captured state is persisted, so a restart mid-punishment
/// still restores it.
/// </summary>
public sealed class GuardExtensionWatchdogService : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan BatteryHealthyInterval = TimeSpan.FromSeconds(30);

    private const string SourceName = "guard-extension";

    private readonly IVolumeService _volume;
    private readonly IColorFilterService _colorFilters;
    private readonly IIslandScheduler _scheduler;
    private readonly Func<IReadOnlyList<GuardExtensionFinding>> _inspect;
    private readonly Action? _repairFiles;
    private readonly IGuardPunishmentStore? _store;
    private readonly ILogger<GuardExtensionWatchdogService>? _log;

    private readonly object _gate = new();
    private GuardPunishmentState? _punishment;
    private string _lastProblemKey = string.Empty;
    private string _lastRepairedProblemKey = string.Empty;
    private bool _repairOnNextCheck = true;
    private IDisposable? _next;
    private bool _started;
    private bool _suspended;
    private bool _onBattery;
    private bool _disposed;

    public GuardExtensionWatchdogService(
        IVolumeService volume,
        IColorFilterService colorFilters,
        IIslandScheduler scheduler,
        Func<IReadOnlyList<GuardExtensionFinding>> inspect,
        Action? repairFiles = null,
        IGuardPunishmentStore? store = null,
        ILogger<GuardExtensionWatchdogService>? log = null)
    {
        _volume = volume ?? throw new ArgumentNullException(nameof(volume));
        _colorFilters = colorFilters ?? throw new ArgumentNullException(nameof(colorFilters));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _inspect = inspect ?? throw new ArgumentNullException(nameof(inspect));
        _repairFiles = repairFiles;
        _store = store;
        _log = log;
    }

    /// <summary>Raised when the set of profiles without the extension changes and is not empty.</summary>
    public event Action<IReadOnlyList<GuardExtensionFinding>>? Violation;

    /// <summary>Raised when every profile has the extension again and the punishment was lifted.</summary>
    public event Action? Cleared;

    public bool IsPunishing
    {
        get { lock (_gate) return _punishment is not null; }
    }

    /// <summary>
    /// Profiles where the extension is mandatory (browser, profile folder). Chosen by the user: only the Edge
    /// "Perfil 1" profile (folder Default). Other profiles are not watched.
    /// </summary>
    public static readonly IReadOnlyList<(string Browser, string Directory)> RequiredProfiles = [("Edge", "Default")];

    /// <summary>Production wiring: reads the cached browser profiles and inspects only the required ones.</summary>
    public static Func<IReadOnlyList<GuardExtensionFinding>> RealInspector(GuardExtensionFiles files) =>
        RealInspector(files, RequiredProfiles, BrowserProfileReader.DefaultBrowsers,
            BrowserProfileReader.GetFileStamp, BrowserProfileReader.ReadShared);

    internal static Func<IReadOnlyList<GuardExtensionFinding>> RealInspector(
        GuardExtensionFiles files,
        IReadOnlyList<(string Browser, string Directory)> required,
        IEnumerable<(string Browser, string UserDataDirectory)> browsers,
        Func<string, FileStamp?> stat,
        Func<string, string?> readFile)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(browsers);
        ArgumentNullException.ThrowIfNull(stat);
        ArgumentNullException.ThrowIfNull(readFile);

        var reader = new CachedBrowserProfileReader(
            browsers.ToArray(),
            stat,
            readFile,
            json => CachedBrowserProfileReader.CompactGuardPreferences(json, files.IsGuardPath, GuardExtensionFiles.StoreIds));
        var stateCache = new Dictionary<(string Browser, string Directory), (FileStamp? SecureStamp, FileStamp? PrefsStamp, GuardExtensionState? State)>();
        return () => InspectCached(files, reader.ReadStamped(required), required, stateCache);
    }

    private static IReadOnlyList<GuardExtensionFinding> InspectCached(
        GuardExtensionFiles files,
        IReadOnlyList<StampedBrowserProfile> all,
        IReadOnlyList<(string Browser, string Directory)> required,
        Dictionary<(string Browser, string Directory), (FileStamp? SecureStamp, FileStamp? PrefsStamp, GuardExtensionState? State)> cache)
    {
        var findings = new List<GuardExtensionFinding>();
        foreach ((string browser, string directory) in required)
        {
            StampedBrowserProfile? found = null;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Browser, browser, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(all[i].Directory, directory, StringComparison.OrdinalIgnoreCase))
                {
                    found = all[i];
                    break;
                }
            }
            if (found is not { } profile)
            {
                // No profile at all for this browser means its list could not be read right now: unknown, skip.
                if (!all.Any(p => string.Equals(p.Browser, browser, StringComparison.OrdinalIgnoreCase))) continue;
                findings.Add(new GuardExtensionFinding(browser, directory, directory, GuardExtensionState.Missing));
                continue;
            }

            var key = (profile.Browser.ToLowerInvariant(), profile.Directory.ToLowerInvariant());
            GuardExtensionState? state;
            if (!profile.Changed
                && cache.TryGetValue(key, out var cached)
                && cached.SecureStamp == profile.SecureStamp
                && cached.PrefsStamp == profile.PrefsStamp)
            {
                // The file stamps did not change since the last parse; only compact guard entries are retained.
                state = cached.State;
            }
            else
            {
                var snapshot = new BrowserProfile(
                    profile.Browser, profile.Directory, profile.DisplayName,
                    profile.SecurePreferencesJson, profile.PreferencesJson);
                state = GuardExtensionInspector.Inspect(snapshot, files.IsGuardPath, GuardExtensionFiles.StoreIds);
                cache[key] = (profile.SecureStamp, profile.PrefsStamp, state);
            }
            if (state is { } known) findings.Add(new GuardExtensionFinding(profile.Browser, profile.Directory, profile.DisplayName, known));
        }

        return findings;
    }

    /// <summary>
    /// Inspects the profiles in <paramref name="required"/>. A required profile that the browser no longer lists
    /// (deleted) is reported as missing; an unreadable one is skipped, never punished.
    /// </summary>
    public static Func<IReadOnlyList<GuardExtensionFinding>> Inspector(
        GuardExtensionFiles files,
        Func<IReadOnlyList<BrowserProfile>> readProfiles,
        IReadOnlyList<(string Browser, string Directory)> required)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(readProfiles);
        ArgumentNullException.ThrowIfNull(required);
        return () =>
        {
            var findings = new List<GuardExtensionFinding>();
            IReadOnlyList<BrowserProfile> all = readProfiles();
            foreach ((string browser, string directory) in required)
            {
                BrowserProfile? profile = all.FirstOrDefault(p =>
                    string.Equals(p.Browser, browser, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Directory, directory, StringComparison.OrdinalIgnoreCase));
                if (profile is null)
                {
                    // No profile at all for this browser means its list could not be read right now: unknown, skip.
                    if (!all.Any(p => string.Equals(p.Browser, browser, StringComparison.OrdinalIgnoreCase))) continue;
                    findings.Add(new GuardExtensionFinding(browser, directory, directory, GuardExtensionState.Missing));
                    continue;
                }

                GuardExtensionState? state = GuardExtensionInspector.Inspect(profile, files.IsGuardPath, GuardExtensionFiles.StoreIds);
                if (state is { } known) findings.Add(new GuardExtensionFinding(profile.Browser, profile.Directory, profile.DisplayName, known));
            }

            return findings;
        };
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            // A punishment left by an earlier run (or by the old Tampermonkey watchdog) is resumed, so that the
            // captured settings are what gets restored once everything is fine.
            _punishment = _store?.Load();
            _repairOnNextCheck = true;
            if (!_suspended)
            {
                // Never run the first IO-heavy check on the caller's (UI) thread: schedule it immediately instead.
                _next ??= _scheduler.Schedule(TimeSpan.Zero, Check);
            }
        }
    }

    /// <summary>Pauses polling during session lock/suspend and slows healthy checks on battery.</summary>
    public void SetPowerState(bool suspended, bool onBattery)
    {
        lock (_gate)
        {
            if (_disposed) return;
            bool wasSuspended = _suspended;
            bool batteryChanged = _onBattery != onBattery;
            _suspended = suspended;
            _onBattery = onBattery;

            if (!_started) return;

            if (suspended)
            {
                _next?.Dispose();
                _next = null;
            }
            else if (wasSuspended)
            {
                _next?.Dispose();
                _next = _scheduler.Schedule(TimeSpan.Zero, Check);
            }
            else if (batteryChanged && _next is not null)
            {
                _next.Dispose();
                _next = null;
                ScheduleNext();
            }
        }
    }

    /// <summary>Runs one check now (internal: tests drive it directly).</summary>
    internal void Check()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _next?.Dispose();
            _next = null;
        }

        bool repairFirst;
        lock (_gate)
        {
            repairFirst = _repairOnNextCheck;
            _repairOnNextCheck = false;
        }
        if (repairFirst) RunRepair();

        IReadOnlyList<GuardExtensionFinding>? findings = TryInspect();
        if (findings is null)
        {
            HandleInspectFailure();
            return;
        }

        GuardExtensionFinding[] problems = findings.Where(f => f.State != GuardExtensionState.Active).ToArray();
        if (problems.Length > 0 && !repairFirst && _repairFiles is not null)
        {
            string problemKey = ProblemKey(problems);
            bool shouldRepair;
            lock (_gate)
            {
                if (_disposed) return;
                shouldRepair = problemKey != _lastRepairedProblemKey;
                _lastRepairedProblemKey = problemKey;
            }

            if (shouldRepair)
            {
                // The extension folder may have diverged (edited, deleted). Repair once per distinct problem set
                // and inspect again; healthy cycles do not touch the extension files.
                RunRepair();
                IReadOnlyList<GuardExtensionFinding>? afterRepair = TryInspect();
                if (afterRepair is null)
                {
                    HandleInspectFailure();
                    return;
                }
                findings = afterRepair;
                problems = findings.Where(f => f.State != GuardExtensionState.Active).ToArray();
            }
        }

        Action? notify = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (problems.Length > 0)
            {
                if (_punishment is null)
                {
                    _punishment = Capture();
                    _store?.Save(_punishment);
                    _log?.LogWarning("Guard extension missing or disabled: {Profiles}. Muting and inverting colors.", Describe(problems));
                }

                Reassert();
                string key = ProblemKey(problems);
                if (key != _lastProblemKey)
                {
                    _lastProblemKey = key;
                    notify = () => Violation?.Invoke(problems);
                }
            }
            else
            {
                _lastProblemKey = string.Empty;
                _lastRepairedProblemKey = string.Empty;
                if (_punishment is { } previous)
                {
                    Restore(previous);
                    _punishment = null;
                    _store?.Clear();
                    _log?.LogInformation("Guard extension active in every profile again; sound and colors restored.");
                    notify = () => Cleared?.Invoke();
                }
            }

            ScheduleNext();
        }

        try { notify?.Invoke(); }
        catch (Exception ex) { _log?.LogDebug(ex, "Guard extension notification handler failed."); }
    }

    private void HandleInspectFailure()
    {
        lock (_gate)
        {
            if (_disposed) return;
            // Unknown is not "fine": an ongoing punishment stays until a successful check clears it.
            if (_punishment is not null) Reassert();
            ScheduleNext();
        }
    }

    private void RunRepair()
    {
        try { _repairFiles?.Invoke(); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not repair the guard extension folder."); }
    }

    private IReadOnlyList<GuardExtensionFinding>? TryInspect()
    {
        try { return _inspect(); }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not inspect the browser profiles; keeping the current state.");
            return null;
        }
    }

    private static string ProblemKey(IEnumerable<GuardExtensionFinding> problems) =>
        string.Join('|', problems.Select(p => $"{p.Browser}/{p.Directory}/{p.State}"));

    private GuardPunishmentState Capture()
    {
        bool muted = false;
        try { muted = _volume.Current.IsMuted; } catch (Exception ex) { _log?.LogDebug(ex, "Could not read the mute state."); }
        ColorFilterState colors = new(Active: false, FilterType: 0, HotkeyEnabled: 0, Configuration: string.Empty);
        try { colors = _colorFilters.GetState(); } catch (Exception ex) { _log?.LogDebug(ex, "Could not read the color filter."); }
        return new GuardPunishmentState(muted, colors, SourceName);
    }

    private void Reassert()
    {
        try { if (!_volume.Current.IsMuted) _volume.SetMuted(true); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not mute for the guard punishment."); }
        try
        {
            if (_colorFilters.GetState() is not { Active: true, FilterType: WindowsColorFilterService.InvertedFilterType })
                _colorFilters.ApplyInverted();
        }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not invert colors for the guard punishment."); }
    }

    private void Restore(GuardPunishmentState previous)
    {
        try { _volume.SetMuted(previous.PreviousMuted); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not restore the mute state."); }
        try { _colorFilters.Restore(previous.PreviousColorFilter); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not restore the color filter."); }
    }

    private void ScheduleNext()
    {
        if (_disposed || _suspended) return;
        TimeSpan wait = _onBattery && _punishment is null ? BatteryHealthyInterval : Interval;
        _next = _scheduler.Schedule(wait, Check);
    }

    private static string Describe(IEnumerable<GuardExtensionFinding> problems) =>
        string.Join(", ", problems.Select(p => $"{p.Label} ({p.State})"));

    /// <summary>Short Portuguese description for the island notice: "Edge · Pessoal: desativada".</summary>
    public static string DescribeForUser(IReadOnlyList<GuardExtensionFinding> problems) =>
        string.Join("; ", problems.Select(p => $"{p.Label}: {(p.State == GuardExtensionState.Disabled ? "desativada" : "ausente")}"));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _next?.Dispose();
            _next = null;
        }
    }
}
