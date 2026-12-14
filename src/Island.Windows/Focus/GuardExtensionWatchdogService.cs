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
    private IDisposable? _next;
    private bool _started;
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

    /// <summary>Production wiring: reads the real browser profiles and inspects the required ones.</summary>
    public static Func<IReadOnlyList<GuardExtensionFinding>> RealInspector(GuardExtensionFiles files) =>
        Inspector(files, BrowserProfileReader.ReadAll, RequiredProfiles);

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
        }

        Check();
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

        try { _repairFiles?.Invoke(); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not repair the guard extension folder."); }

        IReadOnlyList<GuardExtensionFinding> findings;
        try { findings = _inspect(); }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not inspect the browser profiles; keeping the current state.");
            findings = [];
            lock (_gate)
            {
                // Unknown is not "fine": an ongoing punishment stays until a successful check clears it.
                if (_punishment is not null) Reassert();
                ScheduleNext();
            }
            return;
        }

        GuardExtensionFinding[] problems = findings.Where(f => f.State != GuardExtensionState.Active).ToArray();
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
                string key = string.Join('|', problems.Select(p => $"{p.Browser}/{p.Directory}/{p.State}"));
                if (key != _lastProblemKey)
                {
                    _lastProblemKey = key;
                    notify = () => Violation?.Invoke(problems);
                }
            }
            else
            {
                _lastProblemKey = string.Empty;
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
        if (_disposed) return;
        _next = _scheduler.Schedule(Interval, Check);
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
