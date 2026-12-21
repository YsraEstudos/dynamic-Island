using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using Island.App.Shell;
using Island.App.ViewModels;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Budgets;
using Island.Core.Calendar;
using Island.Core.Clipboard;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Idle;
using Island.Core.Models;
using Island.Core.Pomodoro;
using Island.Core.Progress;
using Island.Core.Shelf;
using Island.Windows.Display;

namespace Island.Windows.Tests;

/// <summary>
/// The island surface is pure black, so on equally dark backgrounds (maximized dark windows, dark
/// wallpapers) it needs a hairline outline to remain visible. This pins the shape's border so the
/// outline cannot silently disappear in a future style cleanup.
/// </summary>
[Collection("Calendar WPF")]
public sealed class IslandOutlineTests
{
    [Fact]
    public void IslandShape_HasHairlineOutlineSeparatingItFromDarkBackgrounds()
    {
        WithWindow(new MonitorService(), window =>
        {
            var shape = Assert.IsType<Border>(window.FindName("IslandShape"));

            Assert.Equal(Colors.Black, Assert.IsType<SolidColorBrush>(shape.Background).Color);
            Assert.Equal(new Thickness(1), shape.BorderThickness);
            var outline = Assert.IsType<SolidColorBrush>(shape.BorderBrush);
            Assert.Equal(0x33, outline.Color.A);
            Assert.Equal(0xFF, outline.Color.R);
            Assert.Equal(0xFF, outline.Color.G);
            Assert.Equal(0xFF, outline.Color.B);
        });
    }

    [Fact]
    public void Drag_reads_monitor_geometry_once_per_gesture_or_display_change()
    {
        int reads = 0;
        IReadOnlyList<MonitorInfo> snapshot = [new(0, true, 0, 0, 1920, 1080, 0, 0, 1920, 1040, 1.0)];
        var monitors = new MonitorService(() => { reads++; return snapshot; });

        WithWindow(monitors, window =>
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var dragging = typeof(IslandWindow).GetField("_dragging", instance)!;
            var move = typeof(IslandWindow).GetMethod("OnIslandMouseMove", instance)!;
            var released = typeof(IslandWindow).GetMethod("OnIslandReleased", instance)!;

            WpfStaTestHost.KeepOffscreen(window);
            window.Opacity = 0;
            window.IsHitTestVisible = false;
            window.Show();

            // Exercise the move and release handlers without taking the user's physical mouse capture.
            var mouse = new MouseEventArgs(Mouse.PrimaryDevice, 0);
            var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left);
            dragging.SetValue(window, true);
            int before = reads;
            for (int i = 0; i < 100; i++) move.Invoke(window, [window, mouse]);
            Assert.Equal(1, reads - before);

            window.Nudge();
            before = reads;
            move.Invoke(window, [window, mouse]);
            move.Invoke(window, [window, mouse]);
            released.Invoke(window, [window, up]);
            Assert.Equal(1, reads - before);

            dragging.SetValue(window, true);
            before = reads;
            move.Invoke(window, [window, mouse]);
            Assert.Equal(1, reads - before);
        });
    }

    private static void WithWindow(MonitorService monitors, Action<IslandWindow> action)
    {
        WpfStaTestHost.Run(_ =>
        {
            var settings = new IslandSettings { IdleModeEnabled = false };
            var scheduler = new ManualScheduler();
            var media = new FakeMediaService();
            var volume = new FakeVolumeService();
            using var timer = new PomodoroTimer(scheduler, () => settings);
            using var angry = new AngryPomodoro(timer, () => "test phrase");
            using var schedule = new PomodoroSchedule(timer, angry, scheduler);
            using var weather = new WeatherRefresher(new FakeWeatherService(), new InMemoryWeatherCache(), scheduler, () => DateTimeOffset.Now);
            using var coordinator = new IslandCoordinator(media, volume, new FakeDisplayService(), scheduler, () => settings);
            using var idle = new IdlePresenter(coordinator, timer, schedule, weather, () => settings);
            var feed = new FakeProgressFeed();
            using var tracker = new ProgressTracker(feed, scheduler, () => DateTimeOffset.Now);
            using var progress = new ProgressPresenter(tracker, () => settings);
            var history = new ClipboardHistory(() => settings);
            using var context = new ShelfContext(timer, angry, schedule, new FileTray(), history, new FakeClipboardService(),
                media, new CalendarAgenda(new CalendarStore()), null!, null!, () => settings, _ => { });
            using var vm = new IslandViewModel(coordinator, media, volume, () => settings, context, idle, progress);

            var window = new IslandWindow(vm, monitors, () => settings);
            try
            {
                action(window);
            }
            finally
            {
                window.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void Island_refuses_close_requests_until_internal_shutdown()
    {
        WithWindow(new MonitorService(), window =>
        {
            WpfStaTestHost.KeepOffscreen(window);
            window.Opacity = 0;
            window.IsHitTestVisible = false;
            window.Show();
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;

            window.Close();
            Assert.True(window.IsVisible);

            SendMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            Assert.True(window.IsVisible);

            SendMessageW(hwnd, WmSysCommand, (IntPtr)ScClose, IntPtr.Zero);
            Assert.True(window.IsVisible);

            window.AllowCloseForShutdown();
            window.Close();
            Assert.False(window.IsVisible);
        });
    }

    private const int WmClose = 0x0010;
    private const int WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private sealed class CalendarStore : ICalendarStore
    {
        public CalendarData Load() => CalendarData.Empty;
        public void Save(CalendarData data) { }
    }
}
