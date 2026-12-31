using Island.Core.Abstractions;
using Island.Windows.Display;

namespace Island.Windows.Tests;

public sealed class FullscreenDetectorTests
{
    [Fact]
    public void Evaluate_IsExposedByTheInterface()
    {
        using IDisplayService detector = new FullscreenDetector();

        bool result = detector.Evaluate();

        Assert.Equal(result, detector.IsFullscreenAppActive);
    }

    [Fact]
    public void Evaluate_WithoutStart_MatchesIsFullscreenAppActive()
    {
        using var detector = new FullscreenDetector();

        bool result = detector.Evaluate();

        Assert.Equal(result, detector.IsFullscreenAppActive);
    }

    [Fact]
    public void Evaluate_RepeatedWithSameState_RaisesNoFurtherEvents()
    {
        using var detector = new FullscreenDetector();
        int raised = 0;
        detector.FullscreenChanged += (_, _) => raised++;

        detector.Evaluate();
        int afterFirst = raised;
        detector.Evaluate();   // foreground state unchanged: no new event

        Assert.Equal(afterFirst, raised);
    }

    [Fact]
    public void Start_And_Dispose_DoNotThrow()
    {
        var detector = new FullscreenDetector();

        detector.Start();
        detector.Start();   // idempotent
        detector.SetPowerState(suspended: true, onBattery: true);
        detector.SetPowerState(suspended: false, onBattery: true);
        detector.SetPowerState(suspended: false, onBattery: false);
        detector.Dispose();
        detector.Dispose(); // idempotent
    }

    [Fact]
    public void MatchesGameList_ExactName_Matches()
    {
        Assert.True(FullscreenDetector.MatchesGameList("eldenring", ["eldenring"]));
    }

    [Fact]
    public void MatchesGameList_IgnoresCaseAndExeSuffix()
    {
        Assert.True(FullscreenDetector.MatchesGameList("EldenRing", ["eldenring.exe"]));
        Assert.True(FullscreenDetector.MatchesGameList("EldenRing.exe", ["ELDENRING"]));
    }

    [Fact]
    public void MatchesGameList_IgnoresSurroundingSpaces()
    {
        Assert.True(FullscreenDetector.MatchesGameList("  eldenring ", [" EldenRing.exe "]));
    }

    [Fact]
    public void MatchesGameList_EmptyList_NeverMatches()
    {
        Assert.False(FullscreenDetector.MatchesGameList("eldenring", []));
    }

    [Fact]
    public void MatchesGameList_DifferentOrPartialName_DoesNotMatch()
    {
        Assert.False(FullscreenDetector.MatchesGameList("elden", ["eldenring"]));
        Assert.False(FullscreenDetector.MatchesGameList("eldenring2", ["eldenring"]));
        Assert.False(FullscreenDetector.MatchesGameList("chrome", ["eldenring", "minecraft"]));
    }

    [Fact]
    public void MatchesGameList_BlankProcessName_DoesNotMatch()
    {
        Assert.False(FullscreenDetector.MatchesGameList("", [""]));
        Assert.False(FullscreenDetector.MatchesGameList("   ", ["eldenring"]));
    }

    private const long Maximize = 0x01000000;
    private const long Caption = 0x00C00000;
    private const long ThickFrame = 0x00040000;
    private const long Popup = 0x80000000;

    [Theory]
    [InlineData("eldenring", true)]
    [InlineData("Cyberpunk2077", true)]
    [InlineData(null, true)]          // elevated/unknown process: treat as game so the island stays hidden
    [InlineData("chrome", false)]
    [InlineData("msedge", false)]
    [InlineData("vlc", false)]
    [InlineData("Code", false)]
    [InlineData("DynamicIsland", false)]
    public void IsGameProcess_TreatsEverydayAppsAsNonGames(string? processName, bool expected) =>
        Assert.Equal(expected, FullscreenDetector.IsGameProcess(processName));

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, false)]   // fullscreen on the other monitor used to hide the island
    [InlineData(2, 0, true)]    // no island window yet
    public void CoversOverlayMonitor_OnlyTheIslandsMonitorCounts(int foreground, int overlay, bool expected) =>
        Assert.Equal(expected, FullscreenDetector.CoversOverlayMonitor(foreground, overlay));

    [Theory]
    // Borderless game or browser fullscreen video still flagged as maximized: fullscreen (this used to be missed).
    [InlineData(Popup | Maximize, true, true)]
    // Borderless window that is not maximized: fullscreen.
    [InlineData(Popup, true, true)]
    // Exclusive-style window that keeps a caption but is not maximized and covers the monitor: fullscreen.
    [InlineData(Caption, true, true)]
    // Ordinary maximized window over an auto-hidden taskbar: not fullscreen.
    [InlineData(Caption | Maximize, true, false)]
    [InlineData(Caption | ThickFrame | Maximize, true, false)]
    // Custom-titlebar Electron/Chromium app maximized (keeps the resize frame, no caption): not fullscreen.
    [InlineData(Popup | ThickFrame | Maximize, true, false)]
    [InlineData(ThickFrame | Maximize, true, false)]
    // Anything that does not cover its monitor: not fullscreen.
    [InlineData(Popup | Maximize, false, false)]
    [InlineData(Popup, false, false)]
    public void IsFullscreenGeometry_TreatsMaximizedWindowsWithANativeFrameAsOrdinary(long style, bool covers, bool expected) =>
        Assert.Equal(expected, FullscreenDetector.IsFullscreenGeometry(style, covers));
}
