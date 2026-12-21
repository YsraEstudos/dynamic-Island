using Island.App.ViewModels;
using Island.Core.Configuration;
using Island.Windows.Display;

namespace Island.App.Tests;

public sealed class MonitorIdentityTests
{
    private static MonitorInfo Mon(int index, bool primary, int x, int w, string path, string friendly = "", int h = 1440, double scale = 1.0)
        => new(index, primary, x, 0, w, h, x, 0, w, h, scale, path, friendly);

    private static readonly MonitorInfo Primary = Mon(0, true, 0, 2560, @"MONITOR\AAA\{4d36e96e}\0001", "DELL U2720Q");
    private static readonly MonitorInfo Secondary = Mon(1, false, 2560, 2560, @"MONITOR\BBB\{4d36e96e}\0002", "DELL U2720Q");
    private static MonitorInfo[] Both => [Primary, Secondary];

    [Fact]
    public void ResolveMonitor_ByDevicePath_UsesSavedPanel_EvenWhenIndexMoved()
    {
        var settings = new IslandSettings { MonitorIndex = 0, MonitorDevicePath = Secondary.DevicePath };

        var resolution = IslandPlacement.ResolveMonitor(Both, settings);

        Assert.Equal(Secondary, resolution.Monitor);
        Assert.False(resolution.FellBackToPrimary);
        Assert.False(resolution.NeedsDevicePathMigration);

        var swapped = IslandPlacement.ResolveMonitor(Both, settings with { MonitorIndex = 1, MonitorDevicePath = Primary.DevicePath });
        Assert.Equal(Primary, swapped.Monitor);
    }

    [Fact]
    public void ResolveMonitor_DevicePathMatch_IsCaseInsensitive()
    {
        var settings = new IslandSettings { MonitorDevicePath = Secondary.DevicePath.ToLowerInvariant() };

        Assert.Equal(Secondary, IslandPlacement.ResolveMonitor(Both, settings).Monitor);
    }

    [Fact]
    public void ResolveMonitor_MissingDevicePath_FallsBackToPrimaryExplicitly()
    {
        var settings = new IslandSettings { MonitorIndex = 1, MonitorDevicePath = @"MONITOR\GONE\{4d36e96e}\0009" };

        var resolution = IslandPlacement.ResolveMonitor(Both, settings);

        Assert.Equal(Primary, resolution.Monitor);
        Assert.True(resolution.FellBackToPrimary);
    }

    [Fact]
    public void ResolveMonitor_LegacyIndex_MigratesToDevicePath()
    {
        var settings = new IslandSettings { MonitorIndex = 1, MonitorDevicePath = string.Empty };

        var resolution = IslandPlacement.ResolveMonitor(Both, settings);

        Assert.Equal(Secondary, resolution.Monitor);
        Assert.False(resolution.FellBackToPrimary);
        Assert.True(resolution.NeedsDevicePathMigration);
        Assert.Equal(Secondary.DevicePath, resolution.DevicePathToPersist);
    }

    [Fact]
    public void ResolveMonitor_LegacyOutOfRange_FallsBackAndReports()
    {
        var resolution = IslandPlacement.ResolveMonitor(Both, new IslandSettings { MonitorIndex = 7 });

        Assert.Equal(Primary, resolution.Monitor);
        Assert.True(resolution.FellBackToPrimary);
    }

    [Fact]
    public void CustomPosition_OnMonitorIdentifiedByPath_IsUsable_EvenWithStaleIndex()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            PositionX = 3000,
            PositionY = 100,
            MonitorIndex = 0,
            MonitorDevicePath = Secondary.DevicePath,
        };

        Assert.True(IslandPlacement.CustomPositionUsable(settings, Both));
        Assert.Equal(DockEdge.None, IslandPlacement.EffectiveDock(settings, Both));
    }

    [Fact]
    public void CustomPosition_WhenSavedMonitorVanished_ResetsInsteadOfUsingIndexTarget()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 2560 + 2559,
            PositionY = 400,
            MonitorIndex = 1,
            MonitorDevicePath = @"MONITOR\GONE\{4d36e96e}\0009",
        };

        Assert.False(IslandPlacement.CustomPositionUsable(settings, Both));
        Assert.True(IslandPlacement.NeedsCustomReset(settings, Both));
        Assert.Equal(DockEdge.None, IslandPlacement.EffectiveDock(settings, Both));
    }

    [Fact]
    public void MonitorDisplay_TwinPanels_AreDistinguishable()
    {
        var names = MonitorDisplay.FormatNames(Both);

        Assert.Equal(2, names.Count);
        Assert.NotEqual(names[0], names[1]);
        Assert.Contains("(principal)", names[0]);
        Assert.DoesNotContain("(principal)", names[1]);
        Assert.Contains("DELL U2720Q", names[1]);
        Assert.Contains("(#0001)", names[0]);
        Assert.Contains("(#0002)", names[1]);
        Assert.Contains("2560x1440", names[1]);
    }

    [Fact]
    public void SettingsViewModel_ResolvesSavedDevicePathAndMigratesLegacyIndex()
    {
        var initial = new IslandSettings { MonitorIndex = 1 };
        IslandSettings? applied = null;
        var vm = new SettingsViewModel(initial, [], s => applied = s, monitors: Both);

        Assert.NotNull(applied);
        Assert.Equal(1, applied!.MonitorIndex);
        Assert.Equal(Secondary.DevicePath, applied.MonitorDevicePath);
        Assert.Equal(1, vm.SelectedMonitorIndex);
        Assert.False(vm.HasMonitorWarning);
        Assert.Contains("DELL U2720Q", vm.MonitorNames[1]);
    }

    [Fact]
    public void SettingsViewModel_MissingSavedMonitor_WarnsAndFallsBackToPrimary()
    {
        var initial = new IslandSettings { MonitorIndex = 1, MonitorDevicePath = @"MONITOR\GONE\{4d36e96e}\0009" };
        IslandSettings? applied = null;
        var vm = new SettingsViewModel(initial, [], s => applied = s, monitors: Both);

        Assert.NotNull(applied);
        Assert.Equal(0, applied!.MonitorIndex);
        Assert.Equal(Primary.DevicePath, applied.MonitorDevicePath);
        Assert.Equal(0, vm.SelectedMonitorIndex);
        Assert.True(vm.HasMonitorWarning);
        Assert.NotEmpty(vm.MonitorWarning);
    }

    [Fact]
    public void SettingsViewModel_SelectingMonitor_PersistsDevicePathAndClearsWarning()
    {
        var initial = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 2559,
            PositionY = 400,
            MonitorIndex = 0,
            MonitorDevicePath = @"MONITOR\GONE\{4d36e96e}\0009",
        };
        IslandSettings current = initial;
        var vm = new SettingsViewModel(initial, [], s => current = s, getCurrent: () => current, monitors: Both);

        Assert.True(vm.HasMonitorWarning);

        vm.SelectedMonitorIndex = 1;

        Assert.Equal(1, current.MonitorIndex);
        Assert.Equal(Secondary.DevicePath, current.MonitorDevicePath);
        Assert.False(current.UseCustomPosition);
        Assert.Equal(DockEdge.None, current.Dock);
        Assert.False(vm.HasMonitorWarning);
        Assert.Equal(string.Empty, vm.MonitorWarning);
    }
}
