using Island.App.ViewModels;
using Island.Core.Configuration;
using Island.Windows.Display;

namespace Island.Windows.Tests;

/// <summary>
/// Placement rules that keep the island on the chosen monitor: a saved custom position/dock is honoured
/// only while it sits on that monitor, so the island can never be stranded on a screen nobody is looking at
/// (nor restored onto a monitor that no longer exists).
/// </summary>
public sealed class IslandPlacementTests
{
    private static MonitorInfo Mon(int index, bool primary, int x, int y, int w, int h, double scale = 1.0)
        => new(index, primary, x, y, w, h, x, y, w, h, scale);

    private static readonly MonitorInfo Primary = Mon(0, true, 0, 0, 1920, 1080);
    private static readonly MonitorInfo Secondary = Mon(1, false, 1920, 0, 1920, 1080);
    private static MonitorInfo[] Both => [Primary, Secondary];

    // The incident replay: island docked to the right edge of the second monitor (x=3839) while the
    // chosen monitor is the primary — it must not be honoured, and the dock must not take effect.
    [Fact]
    public void DockedRightOnSecondMonitor_WhilePrimaryChosen_IsDiscarded()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 3839,
            PositionY = 394,
            MonitorIndex = 0,
        };

        Assert.False(IslandPlacement.CustomPositionUsable(settings, Both));
        Assert.True(IslandPlacement.NeedsCustomReset(settings, Both));
        Assert.Equal(DockEdge.None, IslandPlacement.EffectiveDock(settings, Both));
    }

    [Fact]
    public void CustomPosition_OnChosenMonitor_IsUsable()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            PositionX = 960,
            PositionY = 8,
            MonitorIndex = 0,
        };

        Assert.True(IslandPlacement.CustomPositionUsable(settings, Both));
        Assert.False(IslandPlacement.NeedsCustomReset(settings, Both));
        Assert.Equal(DockEdge.None, IslandPlacement.EffectiveDock(settings, Both));
    }

    [Fact]
    public void Docked_OnChosenSecondary_IsUsable_WhenSecondaryIsChosen()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 3839,
            PositionY = 394,
            MonitorIndex = 1,
        };

        Assert.True(IslandPlacement.CustomPositionUsable(settings, Both));
        Assert.Equal(DockEdge.Right, IslandPlacement.EffectiveDock(settings, Both));
    }

    [Fact]
    public void CustomPosition_OnVanishedMonitor_IsNotUsable()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 3839,
            PositionY = 394,
            MonitorIndex = 0,
        };

        Assert.Null(IslandPlacement.MonitorAt([Primary], 3839, 394));
        Assert.False(IslandPlacement.CustomPositionUsable(settings, [Primary]));
        Assert.True(IslandPlacement.NeedsCustomReset(settings, [Primary]));
    }

    [Fact]
    public void NoCustomPosition_NeverNeedsReset()
    {
        Assert.False(IslandPlacement.NeedsCustomReset(new IslandSettings(), Both));
        Assert.Equal(DockEdge.None, IslandPlacement.EffectiveDock(new IslandSettings { Dock = DockEdge.Left }, Both));
    }

    [Fact]
    public void ChosenMonitor_OutOfRange_FallsBackToPrimary()
    {
        Assert.Equal(Primary, IslandPlacement.ChosenMonitor(Both, 7));
        Assert.Equal(Primary, IslandPlacement.ChosenMonitor(Both, -1));
        Assert.Equal(1920, IslandPlacement.ChosenMonitor([], 0).Width);
    }

    [Fact]
    public void NearestMonitor_OffEveryMonitor_PicksClosest()
    {
        Assert.Equal(Secondary, IslandPlacement.NearestMonitor(Both, 5000, 500));
        Assert.Equal(Primary, IslandPlacement.NearestMonitor(Both, -300, 500));
        Assert.Equal(Primary, IslandPlacement.MonitorAt(Both, 1919, 1079));
        Assert.Equal(Secondary, IslandPlacement.MonitorAt(Both, 1920, 0));
    }

    [Fact]
    public void TopCenter_CentresOnTheMonitor()
    {
        var (left, top) = IslandPlacement.TopCenter(Primary, windowWidthDip: 1120, topMarginDip: 8);
        Assert.Equal(400, left);
        Assert.Equal(8, top);

        var scaled = Mon(1, false, 1920, 0, 1920, 1080, scale: 1.5);
        var (leftScaled, topScaled) = IslandPlacement.TopCenter(scaled, windowWidthDip: 1120, topMarginDip: 8);
        Assert.Equal(1360, leftScaled);
        Assert.Equal(8, topScaled);
    }

    [Fact]
    public void PlaceAtPoint_ClampsShapeInsideTheMonitor()
    {
        var placed = IslandPlacement.PlaceAtPoint(3830, 1000, Secondary, windowWidthDip: 1120, shapeWidthDip: 124, shapeHeightDip: 36);
        Assert.Equal(3778, placed.CentreX);
        Assert.Equal(1000, placed.TopY);
        Assert.Equal(3218, placed.LeftDip);

        var clamped = IslandPlacement.PlaceAtPoint(-500, -500, Primary, windowWidthDip: 1120, shapeWidthDip: 124, shapeHeightDip: 36);
        Assert.Equal(62, clamped.CentreX);
        Assert.Equal(0, clamped.TopY);
    }

    [Fact]
    public void PlaceDocked_Right_IsFlushAndCentredOnY()
    {
        var placed = IslandPlacement.PlaceDocked(394, Secondary, DockEdge.Right, windowWidthDip: 1120, windowHeightDip: 330);
        Assert.Equal(2712, placed.LeftDip);
        Assert.Equal(229, placed.TopDip);
        Assert.Equal(394, placed.CentreY);
    }

    [Fact]
    public void PlaceDocked_Left_UsesMarginAndClampsCentre()
    {
        var placed = IslandPlacement.PlaceDocked(5000, Primary, DockEdge.Left, windowWidthDip: 1120, windowHeightDip: 330);
        Assert.Equal(8, placed.LeftDip);
        Assert.Equal(915, placed.CentreY);
        Assert.Equal(750, placed.TopDip);
    }

    [Fact]
    public void DetectDock_EnterLeaveThresholds()
    {
        // Within the enter distance of an edge docks; between enter and leave only stays docked when already there.
        Assert.Equal(DockEdge.Right, IslandPlacement.DetectDock(1900, 100, Primary, DockEdge.None));
        Assert.Equal(DockEdge.Right, IslandPlacement.DetectDock(1860, 100, Primary, DockEdge.Right));
        Assert.Equal(DockEdge.None, IslandPlacement.DetectDock(1860, 100, Primary, DockEdge.None));

        Assert.Equal(DockEdge.Left, IslandPlacement.DetectDock(10, 100, Primary, DockEdge.None));
        Assert.Equal(DockEdge.Left, IslandPlacement.DetectDock(70, 100, Primary, DockEdge.Left));
        Assert.Equal(DockEdge.None, IslandPlacement.DetectDock(70, 100, Primary, DockEdge.None));

        Assert.Equal(DockEdge.None, IslandPlacement.DetectDock(960, 540, Primary, DockEdge.Right));
        Assert.Equal(DockEdge.None, IslandPlacement.DetectDock(2000, 100, Primary, DockEdge.Right));
    }

    [Fact]
    public void WithoutCustomPosition_ClearsOnlyTheCustomSpot()
    {
        var settings = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 3839,
            PositionY = 394,
            MonitorIndex = 1,
            CompactWidth = 180,
        };

        var cleared = IslandPlacement.WithoutCustomPosition(settings);

        Assert.False(cleared.UseCustomPosition);
        Assert.Equal(DockEdge.None, cleared.Dock);
        Assert.Equal(1, cleared.MonitorIndex);
        Assert.Equal(180, cleared.CompactWidth);
    }

    [Fact]
    public void PickingAMonitorInSettings_ClearsTheCustomSpot()
    {
        var initial = new IslandSettings
        {
            UseCustomPosition = true,
            Dock = DockEdge.Right,
            PositionX = 3839,
            PositionY = 394,
            MonitorIndex = 0,
        };
        IslandSettings? saved = null;
        var vm = new SettingsViewModel(initial, ["Primary", "Secondary"], s => saved = s);

        vm.SelectedMonitorIndex = 1;

        Assert.NotNull(saved);
        Assert.Equal(1, saved.MonitorIndex);
        Assert.False(saved.UseCustomPosition);
        Assert.Equal(DockEdge.None, saved.Dock);
    }
}
