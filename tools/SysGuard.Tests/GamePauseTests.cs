namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class FullscreenDetectorTests
{
    private static DisplayLayout TwoMonitors()
    {
        var primary = new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96);
        var secondary = new DisplayInfo("B", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1040), false, 96);
        return DisplayLayout.Create([primary, secondary]);
    }

    private static ForegroundWindow Window(int left, int top, int right, int bottom, string className = "GameWindow", bool visible = true) =>
        new(left, top, right, bottom, className, visible);

    [Fact]
    public void A_window_covering_the_whole_monitor_counts()
    {
        Assert.True(FullscreenDetector.IsFullscreen(Window(0, 0, 1920, 1080), TwoMonitors()));
        Assert.True(FullscreenDetector.IsFullscreen(Window(1920, 0, 3840, 1080), TwoMonitors()));
    }

    [Fact]
    public void A_maximized_window_with_the_taskbar_visible_does_not_count()
    {
        Assert.False(FullscreenDetector.IsFullscreen(Window(0, 0, 1920, 1040), TwoMonitors()));
    }

    [Fact]
    public void A_titled_maximized_window_with_an_auto_hidden_taskbar_does_not_count()
    {
        var window = Window(0, 0, 1920, 1080, "Notepad") with { IsMaximizedWithCaption = true };
        Assert.False(FullscreenDetector.IsFullscreen(window, TwoMonitors()));
    }

    [Fact]
    public void A_windowed_app_does_not_count()
    {
        Assert.False(FullscreenDetector.IsFullscreen(Window(100, 100, 800, 600), TwoMonitors()));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    [InlineData("shell_traywnd")]
    public void Shell_windows_never_count(string className)
    {
        Assert.False(FullscreenDetector.IsFullscreen(Window(0, 0, 1920, 1080, className), TwoMonitors()));
    }

    [Fact]
    public void An_invisible_window_does_not_count()
    {
        Assert.False(FullscreenDetector.IsFullscreen(Window(0, 0, 1920, 1080, visible: false), TwoMonitors()));
    }

    [Fact]
    public void Small_tolerance_covers_borderless_windows()
    {
        Assert.True(FullscreenDetector.IsFullscreen(Window(-1, -1, 1921, 1081), TwoMonitors()));
        Assert.False(FullscreenDetector.IsFullscreen(Window(-20, 0, 1940, 1080), TwoMonitors()));
    }

    [Fact]
    public void Null_window_is_not_fullscreen()
    {
        Assert.False(FullscreenDetector.IsFullscreen(null, TwoMonitors()));
    }
}

public sealed class GamePauseMonitorTests
{
    private sealed class Feed : IForegroundWindowSource
    {
        public ForegroundWindow? Next { get; set; }

        public ForegroundWindow? Current() => Next;
    }

    private static readonly DisplayLayout Layout = DisplayLayout.Create(
    [
        new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96),
    ]);

    private static ForegroundWindow Game => new(0, 0, 1920, 1080, "GameWindow", true);
    private static ForegroundWindow Desktop => new(0, 0, 1920, 1080, "Progman", true);
    private static ForegroundWindow Windowed => new(100, 100, 900, 700, "Notepad", true);

    [Fact]
    public void Two_fullscreen_samples_pause_and_one_window_resumes()
    {
        var feed = new Feed { Next = Game };
        using var monitor = new GamePauseMonitor(feed, Layout);

        Assert.False(monitor.Sample());
        Assert.True(monitor.Sample());

        feed.Next = Windowed;
        Assert.False(monitor.Sample());
    }

    [Fact]
    public void Fullscreen_Chromium_keeps_input_and_clipboard_available()
    {
        var feed = new Feed { Next = Game with { ClassName = "Chrome_WidgetWin_1" } };
        using var monitor = new GamePauseMonitor(feed, Layout);

        Assert.False(monitor.Sample());
        Assert.False(monitor.Sample());
    }

    [Fact]
    public void A_single_fullscreen_sample_does_not_pause()
    {
        var feed = new Feed { Next = Game };
        using var monitor = new GamePauseMonitor(feed, Layout);

        Assert.False(monitor.Sample());
        feed.Next = Windowed;
        Assert.False(monitor.Sample());
    }

    [Fact]
    public void A_capture_request_rechecks_a_stale_pause_immediately()
    {
        var feed = new Feed { Next = Game };
        using var monitor = new GamePauseMonitor(feed, Layout);
        monitor.Sample();
        monitor.Sample();
        Assert.True(monitor.RefreshIfPaused());

        feed.Next = Windowed;
        Assert.False(monitor.RefreshIfPaused());
        Assert.False(monitor.IsPaused);
    }

    [Fact]
    public void The_event_fires_only_when_the_state_changes()
    {
        var feed = new Feed { Next = Game };
        using var monitor = new GamePauseMonitor(feed, Layout);

        var states = new List<bool>();
        monitor.Changed += states.Add;

        monitor.Sample();
        monitor.Sample();   // pausa
        monitor.Sample();   // continua pausado
        feed.Next = Windowed;
        monitor.Sample();   // retoma
        monitor.Sample();   // continua local

        Assert.Equal([true, false], states);
    }

    [Fact]
    public void The_desktop_does_not_pause()
    {
        var feed = new Feed { Next = Desktop };
        using var monitor = new GamePauseMonitor(feed, Layout);

        Assert.False(monitor.Sample());
        Assert.False(monitor.Sample());
    }

    [Fact]
    public void Disabled_monitor_never_pauses()
    {
        var feed = new Feed { Next = Game };
        using var monitor = new GamePauseMonitor(feed, Layout, enabled: () => false);

        Assert.False(monitor.Sample());
        Assert.False(monitor.Sample());
    }
}
