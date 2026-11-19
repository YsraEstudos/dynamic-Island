using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island.App.Shell;
using Island.App.Views.Widgets;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Calendar;
using Island.Core.Clipboard;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;
using Island.Core.Shelf;
using Island.Core.Tasks;

namespace Island.Windows.Tests.Tasks;

/// <summary>Rendering and interaction checks of the focus tasks UI, kept off-screen like the other window tests.</summary>
[Collection("Calendar WPF")]
public sealed class FocusTasksUiTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IDisposable
    {
        public ManualScheduler Scheduler { get; } = new();
        public FocusTaskBoard Board { get; }
        public PomodoroTimer Timer { get; }
        public PomodoroTaskLink Link { get; }

        public Rig()
        {
            Board = new FocusTaskBoard(new InMemoryFocusTaskStore(), () => Now);
            IslandSettings settings = new() { PomodoroFocusMinutes = 1, PomodoroBreakMinutes = 1, PomodoroAutoAdvance = true };
            Timer = new PomodoroTimer(Scheduler, () => settings, () => Now + Scheduler.Now);
            Link = new PomodoroTaskLink(Timer, Board);
        }

        public void FinishFocus() => Scheduler.Advance(TimeSpan.FromMinutes(1));

        public void Dispose()
        {
            Link.Dispose();
            Timer.Dispose();
        }
    }

    [Fact]
    public void The_shelf_catalog_offers_the_focus_tasks_widget()
    {
        WidgetDescriptor widget = Assert.Single(WidgetCatalog.All, item => item.Id == "focustasks");

        Assert.Equal("Tarefas do foco", widget.Title);
        Assert.Equal("Icon.Widget.FocusTasks", widget.IconKey);
        Assert.Equal(300, widget.Width);
    }

    [Fact]
    public void The_pomodoro_widget_shows_the_bound_task_and_the_review_actions()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var rig = new Rig();
            FocusTask task = rig.Board.Add("Estudar cálculo", 3);
            rig.Link.Assign(task.Id);
            using var context = BuildContext(rig.Link);
            var widget = new PomodoroWidget(context);
            Window window = ShowWidget(widget, width: 340, height: 210);
            try
            {
                Pump();
                Assert.Equal("Estudar cálculo", ((TextBlock)widget.FindName("SessionGoalText")).Text);
                Assert.Contains("TAREFA", ((TextBlock)widget.FindName("SessionProfileText")).Text);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)widget.FindName("TaskActions")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)widget.FindName("TaskNextButton")).Visibility);
                Render(window, "pomodoro-widget-task-bound.png");

                rig.Timer.StartPlan(2);
                rig.FinishFocus();
                Pump();
                Assert.Equal(Visibility.Visible, ((FrameworkElement)widget.FindName("TaskNextButton")).Visibility);
                Assert.Contains("CONCLUIU", ((TextBlock)widget.FindName("SessionProfileText")).Text);
                Render(window, "pomodoro-widget-task-review.png");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void The_tasks_window_lists_creates_and_binds_tasks()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var rig = new Rig();
            rig.Board.Add("Escrever o relatório", 3);
            rig.Board.Add("Revisar exercícios");
            rig.Link.Assign(rig.Board.Pending[0].Id);

            Window window = CreateTasksWindow(rig);
            WpfStaTestHost.KeepOffscreen(window);
            try
            {
                window.Show();
                window.UpdateLayout();
                Pump();

                var pending = (StackPanel)window.FindName("PendingList");
                Assert.Equal(2, pending.Children.Count);
                Assert.Contains("Escrever o relatório", ((TextBlock)window.FindName("BindingSummary")).Text);

                var box = (TextBox)window.FindName("NewTaskBox");
                box.Text = "  Nova tarefa  ";
                ((Button)window.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                Assert.Equal(3, rig.Board.Pending.Count);
                Assert.Contains(rig.Board.Pending, task => task.Title == "Nova tarefa");

                Render(window, "focus-tasks-window.png");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void The_task_widget_shows_the_bound_task_and_answers_the_review()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var rig = new Rig();
            FocusTask task = rig.Board.Add("Estudar capítulo 4", 2);
            rig.Board.Add("Ler artigo");
            rig.Link.Assign(task.Id);

            using var context = BuildContext(rig.Link);
            var widget = new FocusTasksWidget(context);
            Window window = ShowWidget(widget);
            try
            {
                Pump();
                var rows = (StackPanel)widget.FindName("Rows");
                Assert.Equal(2, rows.Children.Count);
                Assert.Equal("2 abertas", ((TextBlock)widget.FindName("CountText")).Text);
                Render(window, "focus-tasks-widget-bound.png");

                // A real focus transition raises the review; the widget replaces the first row with the question.
                rig.Timer.StartPlan(2);
                rig.FinishFocus();
                Pump();
                Assert.NotNull(rig.Link.PendingReview);
                Assert.Contains(Buttons(widget), button => AutomationProperties.GetName(button) == "Sim, concluí");
                Render(window, "focus-tasks-widget-review.png");

                Buttons(widget).Single(button => AutomationProperties.GetName(button) == "Sim, concluí")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                Assert.True(rig.Board.Find(task.Id)!.IsCompleted);
                Assert.Null(rig.Link.PendingReview);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void The_review_overlay_asks_and_records_the_answer()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var rig = new Rig();
            FocusTask task = rig.Board.Add("Terminar os slides", 2);
            rig.Link.Assign(task.Id);
            rig.Timer.StartPlan(4);
            rig.FinishFocus();
            FocusTaskReview review = rig.Link.PendingReview!;
            var transition = new PomodoroTransition(PomodoroPhase.Focus, PomodoroPhase.Break, review.Cycle, review.TotalCycles,
                false, true, TimeSpan.FromMinutes(5));

            Window window = CreateReviewWindow(transition, review,
                answer => { if (answer == TaskReviewAnswer.Completed) rig.Link.MarkReviewCompleted(); });
            WpfStaTestHost.KeepOffscreen(window);
            try
            {
                window.Show();
                Pump();

                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ReviewSurface")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("Surface")).Visibility);
                Assert.Equal("Terminar os slides", ((TextBlock)window.FindName("ReviewTaskTitle")).Text);
                Assert.StartsWith("POMODORO 1 DE 4", ((TextBlock)window.FindName("ReviewEyebrow")).Text);
                Render(window, "focus-task-review.png");

                ((Button)window.FindName("DoneButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(rig.Board.Find(task.Id)!.IsCompleted);
                Assert.False(window.IsVisible);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void The_review_overlay_offers_the_next_pomodoro_after_a_no()
    {
        WpfStaTestHost.Run(_ =>
        {
            using var rig = new Rig();
            FocusTask task = rig.Board.Add("Estudar álgebra", 3);
            rig.Link.Assign(task.Id);
            rig.Timer.StartPlan(3);
            rig.FinishFocus();
            FocusTaskReview review = rig.Link.PendingReview!;
            var transition = new PomodoroTransition(PomodoroPhase.Focus, PomodoroPhase.Break, review.Cycle, review.TotalCycles,
                false, true, TimeSpan.FromMinutes(5));

            TaskReviewAnswer? answer = null;
            Window window = CreateReviewWindow(transition, review, value =>
            {
                answer = value;
                if (value == TaskReviewAnswer.KeepForNext) rig.Link.KeepForNextPomodoro();
            });
            WpfStaTestHost.KeepOffscreen(window);
            try
            {
                window.Show();
                Pump();

                ((Button)window.FindName("NotDoneButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("ReviewChoices")).Visibility);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("CarryPanel")).Visibility);
                Pump();
                Render(window, "focus-task-review-carry.png");

                ((Button)window.FindName("CarryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(TaskReviewAnswer.KeepForNext, answer);
                Assert.False(window.IsVisible);
                Assert.Equal(task.Id, rig.Board.ActiveTaskId);
                Assert.Null(rig.Link.PendingReview);
            }
            finally { window.Close(); }
        });
    }

    private static Window CreateTasksWindow(Rig rig)
    {
        Type type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.FocusTasksWindow")!;
        return (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { new FocusTaskLinkActions(rig.Board, rig.Link), false }, null)!;
    }

    private static Window CreateReviewWindow(PomodoroTransition transition, FocusTaskReview review, Action<TaskReviewAnswer> answer)
    {
        Type type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroTransitionWindow")!;
        return (Window)Activator.CreateInstance(type, transition, false, string.Empty, null, review, answer)!;
    }

    private static Window ShowWidget(FrameworkElement widget, double width = 340, double height = 200)
    {
        var window = new Window
        {
            Content = widget,
            Width = width,
            Height = height,
            Background = Brushes.Black,
            WindowStyle = WindowStyle.None,
        };
        WpfStaTestHost.KeepOffscreen(window);
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static ShelfContext BuildContext(PomodoroTaskLink link)
    {
        var settings = new IslandSettings { IdleModeEnabled = false };
        var scheduler = new ManualScheduler();
        var media = new FakeMediaService();
        var timer = new PomodoroTimer(scheduler, () => settings);
        var angry = new AngryPomodoro(timer, () => "test phrase");
        var schedule = new PomodoroSchedule(timer, angry, scheduler);
        return new ShelfContext(timer, angry, schedule, new FileTray(), new ClipboardHistory(() => settings),
            new FakeClipboardService(), media, new CalendarAgenda(new CalendarStore()), null!, null!,
            () => settings, _ => { }, focusTasks: link);
    }

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is Button button) yield return button;
            foreach (Button nested in Buttons(child)) yield return nested;
        }
    }

    private static void Pump(int milliseconds = 650)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Render(Window window, string fileName)
    {
        window.UpdateLayout();
        int width = (int)Math.Max(1, window.ActualWidth);
        int height = (int)Math.Max(1, window.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        if (Environment.GetEnvironmentVariable("FOCUS_TASK_PREVIEW_DIR") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, fileName));
        encoder.Save(stream);
    }

    private sealed class CalendarStore : ICalendarStore
    {
        public CalendarData Load() => CalendarData.Empty;

        public void Save(CalendarData data) { }
    }
}
