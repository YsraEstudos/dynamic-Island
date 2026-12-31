using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Animations;
using Island.App.Shell;
using Island.App.ViewModels;
using Island.App.Views;
using Island.App.Views.Widgets;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Calendar;
using Island.Core.Clipboard;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Idle;
using Island.Core.Pomodoro;
using Island.Core.Progress;
using Island.Core.Shelf;

namespace Island.App.Tests;

[Collection("Calendar WPF")]
public sealed class FluidityTests
{
    [Fact]
    public void CrossFade_shows_incoming_immediately_and_skips_blur_in_software_mode()
    {
        WpfStaTestHost.Run(_ =>
        {
            RenderMode previous = RenderOptions.ProcessRenderMode;
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            try
            {
                var shape = new Border();
                var root = new Grid();
                var compact = new Grid();
                var shelf = new Grid();
                var transitions = new IslandTransitions(shape, root, new UIElement[] { compact, shelf }, reduceAnimations: false);

                transitions.ShowLayer(compact, instant: true);
                Assert.Equal(Visibility.Visible, compact.Visibility);
                Assert.Equal(Visibility.Collapsed, shelf.Visibility);

                bool prepared = false;
                transitions.ShowLayer(shelf, instant: false, beforeIn: () => prepared = true);

                // Cross-fade runs immediately in parallel with no dead wait before revealing the incoming layer.
                Assert.True(prepared);
                Assert.Equal(Visibility.Visible, shelf.Visibility);
                Assert.Equal(Visibility.Visible, compact.Visibility);
                Assert.Null(compact.Effect);
                Assert.Null(shelf.Effect);

                var client = (IFrameClient)transitions;
                client.OnFrame(0.03);
                Assert.Null(compact.Effect);
                Assert.Null(shelf.Effect);
                Assert.True(shelf.Opacity > 0.0);
                Assert.True(compact.Opacity < 1.0);

                // Finish out phase, then finish in phase.
                for (int i = 0; i < 15; i++) client.OnFrame(0.02);
                Assert.Equal(Visibility.Collapsed, compact.Visibility);
                Assert.Equal(Visibility.Visible, shelf.Visibility);
                Assert.Equal(1.0, shelf.Opacity);
            }
            finally
            {
                RenderOptions.ProcessRenderMode = previous;
            }
        });
    }

    [Fact]
    public void Same_layer_with_beforeIn_runs_sequentially_and_mid_flight_retarget_switches_immediately()
    {
        WpfStaTestHost.Run(_ =>
        {
            var shape = new Border();
            var root = new Grid();
            var a = new Grid();
            var b = new Grid();
            var c = new Grid();
            var transitions = new IslandTransitions(shape, root, new UIElement[] { a, b, c }, reduceAnimations: false);
            var client = (IFrameClient)transitions;

            transitions.ShowLayer(a, instant: true);

            bool hooked = false;
            transitions.ShowLayer(a, instant: false, beforeIn: () => hooked = true);
            Assert.False(hooked);
            client.OnFrame(0.10);
            Assert.True(hooked);

            // Switch A -> B, then immediately retarget to C mid-flight.
            for (int i = 0; i < 10; i++) client.OnFrame(0.02);
            transitions.ShowLayer(b, instant: false);
            Assert.Equal(Visibility.Visible, b.Visibility);

            transitions.ShowLayer(c, instant: false);
            Assert.Equal(Visibility.Visible, c.Visibility);
            Assert.Equal(Visibility.Collapsed, a.Visibility);

            for (int i = 0; i < 15; i++) client.OnFrame(0.02);
            Assert.Equal(Visibility.Visible, c.Visibility);
            Assert.Equal(Visibility.Collapsed, b.Visibility);
            Assert.Equal(1.0, c.Opacity);
        });
    }

    [Fact]
    public void ShelfCard_apply_uses_render_transform_without_moving_canvas_position()
    {
        WpfStaTestHost.Run(_ =>
        {
            var descriptor = new WidgetDescriptor("test", "Test", "UiIconCheck", 200, (_, _) => new Border());
            var card = new ShelfCard(descriptor, new Border(), removable: false);

            card.Pose(120.0, 24.0, 0.95, 0.5, instant: true);

            Assert.Equal(0.0, Canvas.GetLeft(card.Root));
            Assert.Equal(0.0, Canvas.GetTop(card.Root));
            var group = Assert.IsType<TransformGroup>(card.Root.RenderTransform);
            var translate = group.Children.OfType<TranslateTransform>().Single();
            Assert.Equal(120.0, translate.X);
            Assert.Equal(ShelfCard.RestTop + 24.0, translate.Y);
        });
    }

    [Fact]
    public void ShelfView_page_switch_keeps_cards_attached_and_allows_immediate_retarget()
    {
        WpfStaTestHost.Run(_ =>
        {
            var settings = new IslandSettings
            {
                ReduceAnimations = false,
                ShelfWidgets = new[] { "counter", "calculator" },
                ShelfRows = new[] { 0, 1 },
            };
            var scheduler = new ManualScheduler();
            var media = new FakeMediaService();
            var volume = new FakeVolumeService();
            using var timer = new PomodoroTimer(scheduler, () => settings);
            using var angry = new AngryPomodoro(timer, () => "test");
            using var schedule = new PomodoroSchedule(timer, angry, scheduler);
            using var weather = new WeatherRefresher(new FakeWeatherService(), new InMemoryWeatherCache(), scheduler, () => DateTimeOffset.Now);
            using var coordinator = new IslandCoordinator(media, volume, new FakeDisplayService(), scheduler, () => settings);
            coordinator.Start();
            using var idle = new IdlePresenter(coordinator, timer, schedule, weather, () => settings);
            using var tracker = new ProgressTracker(new FakeProgressFeed(), scheduler, () => DateTimeOffset.Now);
            using var progress = new ProgressPresenter(tracker, () => settings);
            using var context = new ShelfContext(timer, angry, schedule, new FileTray(), new ClipboardHistory(() => settings),
                new FakeClipboardService(), media, new CalendarAgenda(new MemoryCalendarStore()), null!, null!,
                () => settings, _ => { });
            using var vm = new IslandViewModel(coordinator, media, volume, () => settings, context, idle, progress);

            var shelf = new ShelfView();
            shelf.Attach(vm);
            shelf.SetPresentation(editing: false, settings.GetShelfRows());

            var canvas = Assert.IsType<Canvas>(shelf.FindName("WidgetCanvas"));
            Assert.Single(canvas.Children);
            UIElement page0Card = canvas.Children[0];

            int layoutChanges = 0;
            shelf.LayoutChanged += () => layoutChanges++;

            // First switch raises LayoutChanged synchronously (no 120 ms wait) and keeps page 0 card attached.
            Assert.True(shelf.TryMovePage(1));
            Assert.Equal(1, shelf.Page);
            Assert.Equal(1, layoutChanges);
            Assert.Equal(2, canvas.Children.Count);
            Assert.Contains(page0Card, canvas.Children.Cast<UIElement>());

            // Can immediately reverse mid-flight without being locked out.
            Assert.True(shelf.TryMovePage(-1));
            Assert.Equal(0, shelf.Page);
            Assert.Equal(2, layoutChanges);

            // Stepping the pump settles leaving card to Collapsed while keeping it attached.
            var client = (IFrameClient)shelf;
            for (int i = 0; i < 40; i++) client.OnFrame(0.02);
            Assert.Equal(Visibility.Visible, page0Card.Visibility);
            UIElement page1Card = canvas.Children.Cast<UIElement>().First(c => !ReferenceEquals(c, page0Card));
            Assert.Equal(Visibility.Collapsed, page1Card.Visibility);
            Assert.Equal(2, canvas.Children.Count);
        });
    }

    [Fact]
    public void CalendarWidget_skips_redundant_build_on_first_load()
    {
        WpfStaTestHost.Run(_ =>
        {
            var settings = new IslandSettings { ReduceAnimations = true };
            var context = new ShelfContext(null!, null!, null!, null!, null!, null!, null!,
                new CalendarAgenda(new MemoryCalendarStore()), null!, null!, () => settings, _ => { });
            var widget = new CalendarWidget(context);
            var grid = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(widget.FindName("DayGrid"));
            UIElement firstChildBeforeLoad = grid.Children[10];

            var window = WpfStaTestHost.KeepOffscreen(new Window { Content = widget, ShowInTaskbar = false, Width = 320, Height = 210 });
            try
            {
                window.Show();
                Pump();
                Assert.Same(firstChildBeforeLoad, grid.Children[10]);
            }
            finally
            {
                window.Close();
                Pump();
            }
        });
    }

    [Fact]
    public void OutsideClickWatcher_supports_rapid_start_stop_and_dispose()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var watcher = new OutsideClickWatcher(Dispatcher.CurrentDispatcher, (_, _) => false, () => { });
            for (int i = 0; i < 10; i++)
            {
                watcher.Start();
                watcher.Stop();
            }
            watcher.Start();
        });
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class MemoryCalendarStore : ICalendarStore
    {
        public CalendarData Load() => CalendarData.Empty;
        public void Save(CalendarData data) { }
    }
}
