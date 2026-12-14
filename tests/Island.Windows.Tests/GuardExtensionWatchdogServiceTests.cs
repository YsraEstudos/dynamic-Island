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

        public void Tick() => Scheduler.Advance(GuardExtensionWatchdogService.Interval);
    }

    private static GuardExtensionFinding Active(string dir) => new("Edge", dir, dir, GuardExtensionState.Active);

    private static GuardExtensionFinding Disabled(string dir) => new("Edge", dir, dir, GuardExtensionState.Disabled);

    private static GuardExtensionFinding Missing(string browser, string dir) => new(browser, dir, dir, GuardExtensionState.Missing);

    [Fact]
    public void Everything_active_changes_nothing_but_keeps_checking_and_repairing()
    {
        var h = new Harness();
        using var service = h.Service;
        service.Start();
        h.Tick();
        h.Tick();

        Assert.False(service.IsPunishing);
        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(0, h.Colors.ApplyInvertedCount);
        Assert.Empty(h.Violations);
        Assert.Equal(3, h.Repairs);
        Assert.Equal(1, h.Scheduler.PendingCount);
    }

    [Fact]
    public void Disabling_in_one_profile_mutes_inverts_and_notifies_once()
    {
        var h = new Harness();
        using var service = h.Service;
        service.Start();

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
        service.Start();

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
        service.Start();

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
        service.Start();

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

        service.Start(); // everything is active now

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
        service.Start();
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
        service.Start();
        Assert.False(service.IsPunishing);
    }

    [Fact]
    public void Dispose_stops_the_checks()
    {
        var h = new Harness();
        h.Service.Start();
        h.Service.Dispose();
        h.Tick();
        Assert.Equal(1, h.Repairs);
        Assert.Equal(0, h.Scheduler.PendingCount);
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
}
