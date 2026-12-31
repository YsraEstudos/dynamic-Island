using Island.Core.Abstractions;
using Island.Core.Fakes;
using Island.Core.Focus;
using Island.Windows.Focus;

namespace Island.Windows.Tests;

public class GuardExtensionWatchdogServiceTests
{
    private static readonly ColorFilterState NormalColors = new(Active: false, FilterType: 0, HotkeyEnabled: 1, Configuration: "x");

    private sealed class FakeStore(GuardPunishmentState? initial = null) : IGuardPunishmentStore
    {
        public GuardPunishmentState? Saved { get; private set; } = initial;

        public GuardPunishmentState? Load() => Saved;

        public void Save(GuardPunishmentState state) => Saved = state;

        public void Clear() => Saved = null;
    }

    private sealed class Harness
    {
        public FakeVolumeService Volume { get; } = new();
        public FakeColorFilterService Colors { get; }
        public ManualScheduler Scheduler { get; } = new();
        public FakeStore Store { get; }
        public GuardExtensionWatchdogService Service { get; }
        public List<IReadOnlyList<GuardExtensionFinding>> Violations { get; } = [];
        public int ClearedCount { get; private set; }
        public int Repairs { get; private set; }
        public List<GuardExtensionFinding> Findings { get; set; } = [Active("Default")];
        public bool InspectThrows { get; set; }

        public Harness(GuardPunishmentState? persisted = null, ColorFilterState? colors = null)
        {
            Store = new FakeStore(persisted);
            Colors = new FakeColorFilterService(colors ?? NormalColors);
            Service = new GuardExtensionWatchdogService(
                Volume, Colors, Scheduler,
                () => InspectThrows ? throw new IOException("locked") : Findings,
                repairFiles: () => Repairs++,
                store: Store);
            Service.Violation += Violations.Add;
            Service.Cleared += () => ClearedCount++;
        }

        public void StartAndRunFirstCheck()
        {
            Service.Start();
            Scheduler.Advance(TimeSpan.Zero);
        }

        public void Tick() => Scheduler.Advance(GuardExtensionWatchdogService.Interval);
    }

    private static GuardExtensionFinding Active(string dir) => new("Edge", dir, dir, GuardExtensionState.Active);

    private static GuardExtensionFinding Disabled(string dir) => new("Edge", dir, dir, GuardExtensionState.Disabled);

    private static GuardExtensionFinding Missing(string browser, string dir) => new(browser, dir, dir, GuardExtensionState.Missing);

    [Fact]
    public void Everything_active_changes_nothing_and_repairs_only_on_the_first_check()
    {
        var h = new Harness();
        using var service = h.Service;
        service.Start();
        Assert.Equal(0, h.Repairs);   // the first check is scheduled off the caller's thread

        h.Scheduler.Advance(TimeSpan.Zero);
        h.Tick();
        h.Tick();

        Assert.False(service.IsPunishing);
        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(0, h.Colors.ApplyInvertedCount);
        Assert.Empty(h.Violations);
        Assert.Equal(1, h.Repairs);
        Assert.Equal(1, h.Scheduler.PendingCount);
    }

    [Fact]
    public void Disabling_in_one_profile_mutes_inverts_and_notifies_once()
    {
        var h = new Harness();
        using var service = h.Service;
        h.StartAndRunFirstCheck();

        h.Findings = [Active("Default"), Disabled("Profile 2")];
        h.Tick();
        h.Tick();

        Assert.True(service.IsPunishing);
        Assert.True(h.Volume.Current.IsMuted);
        Assert.True(h.Colors.GetState().Active);
        Assert.Single(h.Violations);
        Assert.Equal("Profile 2", Assert.Single(h.Violations[0]).Directory);
        Assert.Equal(new GuardPunishmentState(false, NormalColors, "guard-extension"), h.Store.Saved);
    }

    [Fact]
    public void Manual_unmute_and_color_change_are_undone_on_the_next_check()
    {
        var h = new Harness();
        using var service = h.Service;
        h.Findings = [Missing("Chrome", "Default")];
        h.StartAndRunFirstCheck();

        h.Volume.SetMuted(false);
        h.Colors.Restore(NormalColors);
        h.Tick();

        Assert.True(h.Volume.Current.IsMuted);
        Assert.True(h.Colors.GetState().Active);
        Assert.Equal(2, h.Colors.ApplyInvertedCount);
    }

    [Fact]
    public void Turning_it_back_on_restores_the_captured_sound_and_colors()
    {
        var h = new Harness();
        using var service = h.Service;
        h.Volume.SetMuted(true); // already muted before: stays muted afterwards
        h.StartAndRunFirstCheck();

        h.Findings = [Disabled("Default")];
        h.Tick();
        h.Findings = [Active("Default")];
        h.Tick();

        Assert.False(service.IsPunishing);
        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal(NormalColors, h.Colors.GetState());
        Assert.Null(h.Store.Saved);
        Assert.Equal(1, h.ClearedCount);
    }

    [Fact]
    public void A_new_problem_while_punishing_notifies_again_without_recapturing()
    {
        var h = new Harness();
        using var service = h.Service;
        h.StartAndRunFirstCheck();

        h.Findings = [Disabled("Default")];
        h.Tick();
        h.Findings = [Disabled("Default"), Missing("Chrome", "Profile 1")];
        h.Tick();

        Assert.Equal(2, h.Violations.Count);
        Assert.False(h.Store.Saved!.PreviousMuted); // still the state from before the first punishment
        Assert.False(h.Store.Saved.PreviousColorFilter.Active);
    }

    [Fact]
    public void A_punishment_from_a_previous_run_is_resumed_and_restored_with_its_captured_state()
    {
        var before = new GuardPunishmentState(false, NormalColors, "guard-extension");
        var h = new Harness(persisted: before, colors: NormalColors with { Active = true, FilterType = 1 });
        using var service = h.Service;
        h.Volume.SetMuted(true);

        h.StartAndRunFirstCheck(); // everything is active now

        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(NormalColors, h.Colors.GetState());
        Assert.Null(h.Store.Saved);
    }

    [Fact]
    public void A_failed_read_never_starts_a_punishment_and_never_lifts_one()
    {
        var h = new Harness();
        using var service = h.Service;
        h.InspectThrows = true;
        h.StartAndRunFirstCheck();
        Assert.False(service.IsPunishing);

        h.InspectThrows = false;
        h.Findings = [Disabled("Default")];
        h.Tick();
        h.InspectThrows = true;
        h.Volume.SetMuted(false);
        h.Tick();

        Assert.True(service.IsPunishing);
        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal(1, h.Scheduler.PendingCount);
    }

    [Fact]
    public void No_browser_profiles_means_no_punishment()
    {
        var h = new Harness { Findings = [] };
        using var service = h.Service;
        h.StartAndRunFirstCheck();
        Assert.False(service.IsPunishing);
    }

    [Fact]
    public void Dispose_stops_the_checks()
    {
        var h = new Harness();
        h.Service.Start();
        h.Service.Dispose();
        h.Tick();
        Assert.Equal(0, h.Repairs);
        Assert.Equal(0, h.Scheduler.PendingCount);
    }

    [Fact]
    public void A_diverged_folder_is_repaired_once_per_problem_set()
    {
        var h = new Harness();
        using var service = h.Service;
        h.StartAndRunFirstCheck();
        Assert.Equal(1, h.Repairs);

        h.Findings = [Disabled("Default")];
        h.Tick();
        Assert.Equal(2, h.Repairs);
        Assert.True(service.IsPunishing);

        h.Tick();
        Assert.Equal(2, h.Repairs);   // same problem set: no IO every 10 s
    }

    [Fact]
    public void Cached_inspector_reads_and_parses_only_required_files_that_changed()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-watchdog-" + Guid.NewGuid().ToString("N"));
        string userData = Path.Combine(root, "Edge", "User Data");
        string defaultDir = Path.Combine(userData, "Default");
        string otherDir = Path.Combine(userData, "Profile 2");
        string chromeData = Path.Combine(root, "Chrome", "User Data");
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(otherDir);
        Directory.CreateDirectory(chromeData);
        try
        {
            string localState = Path.Combine(userData, "Local State");
            string secure = Path.Combine(defaultDir, "Secure Preferences");
            string prefs = Path.Combine(defaultDir, "Preferences");
            string otherSecure = Path.Combine(otherDir, "Secure Preferences");
            string enabled = """{"extensions":{"settings":{"mpkdmogfcfmmgdnlcpokpifapanjnahg":{"path":"C:\\guard"}}}}""";
            string empty = """{"extensions":{"settings":{}}}""";
            File.WriteAllText(localState, """{"profile":{"info_cache":{"Default":{"name":"Pessoal"},"Profile 2":{"name":"Outro"}}}}""");
            File.WriteAllText(secure, enabled);
            File.WriteAllText(prefs, empty);
            File.WriteAllText(otherSecure, empty);

            var stamps = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase)
            {
                [localState] = new(1, 1),
                [secure] = new(enabled.Length, 1),
                [prefs] = new(empty.Length, 1),
                [otherSecure] = new(empty.Length, 1),
            };
            var readCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var statCalls = new List<string>();
            FileStamp? Stat(string path)
            {
                statCalls.Add(path);
                return stamps.TryGetValue(path, out FileStamp stamp) ? stamp : null;
            }
            string? Read(string path)
            {
                readCounts[path] = readCounts.GetValueOrDefault(path) + 1;
                return File.ReadAllText(path);
            }

            var files = new GuardExtensionFiles(@"C:\guard");
            var inspect = GuardExtensionWatchdogService.RealInspector(
                files,
                [("Edge", "Default")],
                [("Edge", userData), ("Chrome", chromeData)],
                Stat,
                Read);

            GuardExtensionFinding first = Assert.Single(inspect());
            Assert.Equal(GuardExtensionState.Active, first.State);
            Assert.Equal(1, readCounts[localState]);
            Assert.Equal(1, readCounts[secure]);
            Assert.Equal(1, readCounts[prefs]);
            Assert.False(readCounts.ContainsKey(otherSecure));
            Assert.DoesNotContain(statCalls, p => p.StartsWith(chromeData, StringComparison.OrdinalIgnoreCase));

            // Content changed but the stat stamp did not: the cached read and parse are reused.
            File.WriteAllText(secure, empty);
            Assert.Equal(GuardExtensionState.Active, Assert.Single(inspect()).State);
            Assert.Equal(1, readCounts[secure]);

            // Stamp changed for Secure Preferences only: only that file is reread and reparsed.
            stamps[secure] = new(empty.Length, 2);
            File.WriteAllText(secure, empty);
            Assert.Equal(GuardExtensionState.Missing, Assert.Single(inspect()).State);
            Assert.Equal(2, readCounts[secure]);
            Assert.Equal(1, readCounts[localState]);
            Assert.Equal(1, readCounts[prefs]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Only_the_required_profiles_are_inspected()
    {
        var files = new GuardExtensionFiles(@"C:\guard");
        string enabled = """{"extensions":{"settings":{"mpkdmogfcfmmgdnlcpokpifapanjnahg":{"path":"C:\\guard"}}}}""";
        string empty = """{"extensions":{"settings":{}}}""";
        List<BrowserProfile> profiles =
        [
            new("Edge", "Default", "Perfil 1", enabled, null),
            new("Edge", "Profile 2", "Profile 1", empty, null),
            new("Chrome", "Default", "Israel", empty, null),
        ];
        var inspect = GuardExtensionWatchdogService.Inspector(files, () => profiles, [("Edge", "Default")]);

        GuardExtensionFinding only = Assert.Single(inspect());
        Assert.Equal(("Edge", "Default", GuardExtensionState.Active), (only.Browser, only.Directory, only.State));

        profiles[0] = profiles[0] with { SecurePreferencesJson = empty };
        Assert.Equal(GuardExtensionState.Missing, Assert.Single(inspect()).State);
    }

    [Fact]
    public void A_deleted_required_profile_is_missing_but_an_unreadable_browser_is_skipped()
    {
        var files = new GuardExtensionFiles(@"C:\guard");
        List<BrowserProfile> profiles = [new("Edge", "Profile 2", "Outro", "{}", null)];
        var inspect = GuardExtensionWatchdogService.Inspector(files, () => profiles, [("Edge", "Default")]);
        Assert.Equal(GuardExtensionState.Missing, Assert.Single(inspect()).State);

        profiles.Clear();
        Assert.Empty(inspect());
    }

    [Fact]
    public void User_text_names_each_profile_and_what_is_wrong()
    {
        string text = GuardExtensionWatchdogService.DescribeForUser(
            [new("Edge", "Default", "Pessoal", GuardExtensionState.Disabled), new("Chrome", "Profile 1", "Trabalho", GuardExtensionState.Missing)]);
        Assert.Equal("Edge · Pessoal: desativada; Chrome · Trabalho: ausente", text);
    }

    [Fact]
    public void Power_state_pauses_polling_while_suspended_and_slows_healthy_checks_on_battery()
    {
        var h = new Harness();
        using var service = h.Service;
        h.StartAndRunFirstCheck();

        service.SetPowerState(suspended: true, onBattery: true);
        Assert.Equal(0, h.Scheduler.PendingCount);

        service.SetPowerState(suspended: false, onBattery: true);
        Assert.Equal(1, h.Scheduler.PendingCount);
        h.Scheduler.Advance(TimeSpan.Zero); // immediate check on resume
        Assert.Equal(1, h.Scheduler.PendingCount);

        // On battery while healthy, the next check is scheduled at BatteryHealthyInterval (not Interval).
        int repairsBefore = h.Repairs;
        h.Scheduler.Advance(GuardExtensionWatchdogService.Interval);
        Assert.Equal(1, h.Scheduler.PendingCount);
        Assert.Equal(repairsBefore, h.Repairs);
    }

    [Fact]
    public void CompactGuardPreferences_Strips_Unrelated_Extensions()
    {
        var files = new GuardExtensionFiles(@"C:\guard");
        string large = """
        {
          "extensions": {
            "settings": {
              "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa": {"path": "C:\\other\\ext", "blob": "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"},
              "mpkdmogfcfmmgdnlcpokpifapanjnahg": {"path": "C:\\guard", "disable_reasons": 0}
            }
          },
          "unrelated": "yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy"
        }
        """;

        string compact = CachedBrowserProfileReader.CompactGuardPreferences(large, files.IsGuardPath, GuardExtensionFiles.StoreIds);
        Assert.True(compact.Length < large.Length);
        Assert.DoesNotContain("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", compact);
        Assert.DoesNotContain("unrelated", compact);

        var state = GuardExtensionInspector.Inspect(
            new BrowserProfile("Edge", "Default", "Pessoal", compact, null),
            files.IsGuardPath,
            GuardExtensionFiles.StoreIds);
        Assert.Equal(GuardExtensionState.Active, state);
    }
}
