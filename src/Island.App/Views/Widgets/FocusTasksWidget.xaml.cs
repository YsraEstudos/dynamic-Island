using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Shell;
using Island.App.Widgets;
using Island.Core.Tasks;
using Border = System.Windows.Controls.Border;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using UserControl = System.Windows.Controls.UserControl;

namespace Island.App.Views.Widgets;

/// <summary>
/// Shelf card (300 x 152) with the focus tasks: the task bound to the pomodoro first, then up to two other pending
/// tasks. Clicking a pending task binds it to the pomodoro, even while the focus is already counting down. When a focus
/// ended with a bound task, the first row turns into the review question with the "done" and "carry to the next
/// pomodoro" answers, so the island itself can ask without the full-screen interlude. The ＋ button opens
/// <see cref="FocusTasksWindow"/> for creating and editing tasks.
/// </summary>
public partial class FocusTasksWidget : UserControl
{
    private const int MaxRows = 3;

    private static readonly Brush Orange = Frozen(0xFF, 0x9F, 0x0A, 0xFF);
    private static readonly Brush OrangeSoft = Frozen(0x33, 0xFF, 0x9F, 0x0A);
    private static readonly Brush Green = Frozen(0x30, 0xD1, 0x58, 0xFF);
    private static readonly Brush Chip = Frozen(0x2C, 0x2C, 0x2E, 0xFF);
    private static readonly Brush Grey = Frozen(0xA1, 0xA1, 0xA6, 0xFF);
    private static readonly Brush White = Frozen(0xF2, 0xF2, 0xF7, 0xFF);

    private readonly ShelfContext _ctx;
    private readonly UiSignal _signal;
    private bool _subscribed;

    public FocusTasksWidget(ShelfContext ctx)
    {
        InitializeComponent();
        _ctx = ctx;
        _signal = new UiSignal(Dispatcher, Refresh);
        OpenButton.Click += () => OpenWindow();
        Loaded += (_, _) => Subscribe();
        Unloaded += (_, _) => Unsubscribe();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        if (_ctx.FocusTasks is { } link)
        {
            link.Board.Changed += OnTasksChanged;
            link.ReviewRequested += OnReviewRequested;
            link.ReviewResolved += OnReviewResolved;
        }

        Refresh();
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        if (_ctx.FocusTasks is { } link)
        {
            link.Board.Changed -= OnTasksChanged;
            link.ReviewRequested -= OnReviewRequested;
            link.ReviewResolved -= OnReviewResolved;
        }
    }

    /// <summary>Arbitrary thread (a timer transition can raise the review).</summary>
    private void OnTasksChanged() => _signal.Signal();

    /// <summary>Arbitrary thread.</summary>
    private void OnReviewRequested(FocusTaskReview review) => _signal.Signal();

    /// <summary>Arbitrary thread.</summary>
    private void OnReviewResolved() => _signal.Signal();

    private void OpenWindow()
    {
        if (_ctx.FocusTasks is not { } link) return;
        FocusTasksWindow.ShowFor(link.Board, link, _ctx.Settings().ReduceAnimations, Window.GetWindow(this));
        Refresh();
    }

    private void Refresh()
    {
        Rows.Children.Clear();
        CountText.Text = string.Empty;

        if (_ctx.FocusTasks is not { } link)
        {
            EmptyText.Text = "Tarefas dos pomodoros indisponíveis";
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        FocusTaskBoard board = link.Board;
        if (!board.IsAvailable)
        {
            EmptyText.Text = "Não foi possível ler as tarefas";
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        IReadOnlyList<FocusTask> pending = board.Pending;
        CountText.Text = pending.Count == 0 ? string.Empty
            : pending.Count == 1 ? "1 aberta" : $"{pending.Count} abertas";

        FocusTaskReview? review = link.PendingReview;
        int rows = 0;
        if (review is not null && rows < MaxRows)
        {
            Rows.Children.Add(BuildReviewRow(review, link));
            rows++;
        }

        foreach (FocusTask task in pending)
        {
            if (rows >= MaxRows) break;
            if (review is not null && review.Task.Id == task.Id) continue;
            Rows.Children.Add(BuildTaskRow(task, task.Id == board.ActiveTaskId, link));
            rows++;
        }

        EmptyText.Text = pending.Count == 0
            ? "Nenhuma tarefa · toque em ＋"
            : review is null && board.ActiveTaskId is null ? "Toque numa tarefa para vincular" : string.Empty;
        EmptyText.Visibility = rows == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The question after a focus ended: "Concluiu esta tarefa?" with the two answers.</summary>
    private UIElement BuildReviewRow(FocusTaskReview review, PomodoroTaskLink link)
    {
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = "CONCLUIU ESTA TAREFA?",
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            Foreground = Orange,
        });
        labels.Children.Add(new TextBlock
        {
            Text = review.Task.Title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var answers = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        answers.Children.Add(MiniButton("UiIconCheck", Green, "Sim, concluí", () => link.MarkReviewCompleted()));
        answers.Children.Add(MiniButton("IconNext", Orange, "Não, jogar para o próximo pomodoro", () => link.KeepForNextPomodoro()));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(labels);
        Grid.SetColumn(answers, 1);
        grid.Children.Add(answers);
        return new Border
        {
            Background = OrangeSoft,
            BorderBrush = Orange,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 3),
            Child = grid,
        };
    }

    /// <summary>A pending task: bound one is highlighted and can be completed right here; any other binds on click.</summary>
    private UIElement BuildTaskRow(FocusTask task, bool bound, PomodoroTaskLink link)
    {
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = task.Title,
            FontSize = 12,
            FontWeight = bound ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = bound ? White : White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        labels.Children.Add(new TextBlock
        {
            Text = bound
                ? $"Em andamento · {task.PomodorosSpent} de {task.PlannedPomodoros}"
                : $"{task.PomodorosSpent} de {task.PlannedPomodoros} pomodoros",
            FontSize = 10,
            Foreground = bound ? Orange : Grey,
            Margin = new Thickness(0, 1, 0, 0),
        });

        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1.5),
            BorderBrush = bound ? Orange : Grey,
            Background = bound ? Orange : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        UIElement trailing = bound
            ? MiniButton("UiIconCheck", Green, $"Concluir {task.Title}", () => link.CompleteTask(task.Id))
            : LinkGlyph();

        var row = Card(dot, labels, trailing, bound ? Orange : Brushes.Transparent, bound ? OrangeSoft : Brushes.Transparent,
            padding: new Thickness(7, 5, 6, 5));
        row.ToolTip = bound ? "Abrir as tarefas do foco" : "Vincular esta tarefa ao pomodoro atual";
        row.Cursor = Cursors.Hand;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (bound) OpenWindow();
            else link.Assign(task.Id);
        };
        return row;
    }

    /// <summary>One row: an optional leading glyph, the labels, and a trailing control (or stack of controls).</summary>
    private static Border Card(UIElement leading, UIElement labels, UIElement trailing, Brush border, Brush background,
        Thickness padding)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(leading);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        Grid.SetColumn(trailing, 2);
        grid.Children.Add(trailing);
        return new Border
        {
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(border == Brushes.Transparent ? 0 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = padding,
            Margin = new Thickness(0, 0, 0, 3),
            Child = grid,
        };
    }

    private System.Windows.Shapes.Path LinkGlyph() => new()
    {
        Data = (Geometry)FindResource("WidgetIcon.Link"),
        Stroke = Grey,
        StrokeThickness = 1.8,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Stretch = Stretch.Uniform,
        Width = 12,
        Height = 12,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(6, 0, 4, 0),
    };

    private Button MiniButton(string geometryKey, Brush brush, string tooltip, Action action)
    {
        var button = new Button
        {
            Style = (Style)FindResource("FocusTaskMiniButtonStyle"),
            ToolTip = tooltip,
            Content = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource(geometryKey),
                Stroke = brush,
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Width = 11,
                Height = 11,
            },
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => action();
        return button;
    }

    private static Brush Frozen(byte r, byte g, byte b, byte a)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
