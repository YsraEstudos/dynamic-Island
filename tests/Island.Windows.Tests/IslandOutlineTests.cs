using System.Windows;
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

            var window = new IslandWindow(vm, new MonitorService(), () => settings);
            try
            {
                var shape = Assert.IsType<Border>(window.FindName("IslandShape"));

                // Fill stays pure black; the outline is translucent white so the silhouette reads on any background.
                Assert.Equal(Colors.Black, Assert.IsType<SolidColorBrush>(shape.Background).Color);
                Assert.Equal(new Thickness(1), shape.BorderThickness);
                var outline = Assert.IsType<SolidColorBrush>(shape.BorderBrush);
                Assert.Equal(0x33, outline.Color.A);
                Assert.Equal(0xFF, outline.Color.R);
                Assert.Equal(0xFF, outline.Color.G);
                Assert.Equal(0xFF, outline.Color.B);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class CalendarStore : ICalendarStore
    {
        public CalendarData Load() => CalendarData.Empty;
        public void Save(CalendarData data) { }
    }
}
