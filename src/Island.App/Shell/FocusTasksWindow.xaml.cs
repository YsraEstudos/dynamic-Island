using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Island.Core.Tasks;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using Path = System.Windows.Shapes.Path;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Island.App.Shell;

/// <summary>
/// Task list of the focus pomodoros: create, complete, reopen, delete, plan how many pomodoros each one takes and bind
/// one of them to the current (or next) pomodoro, even while a focus is already counting down. One window at a time.
/// All state lives in <see cref="FocusTaskBoard"/>; this window only renders it and forwards the actions.
/// </summary>
public partial class FocusTasksWindow : Window
{
    private static FocusTasksWindow? _open;

    private readonly FocusTaskLinkActions _actions;
    private readonly bool _reduceAnimations;
    private int _planned = 1;

    private FocusTasksWindow(FocusTaskLinkActions actions, bool reduceAnimations)
    {
        ArgumentNullException.ThrowIfNull(actions);
        InitializeComponent();
        _actions = actions;
        _reduceAnimations = reduceAnimations;

        CloseButton.Click += (_, _) => Close();
        AddButton.Click += (_, _) => AddFromBox();
        LessPlannedButton.Click += (_, _) => SetPlanned(_planned - 1);
        MorePlannedButton.Click += (_, _) => SetPlanned(_planned + 1);
        NewTaskBox.KeyDown += OnNewTaskKeyDown;
        NewTaskBox.TextChanged += (_, _) => UpdatePlaceholder();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };

        _actions.Board.Changed += OnBoardChanged;
        Closed += (_, _) =>
        {
            _actions.Board.Changed -= OnBoardChanged;
            if (ReferenceEquals(_open, this)) _open = null;
        };
        Loaded += (_, _) =>
        {
            PlayEntrance();
            NewTaskBox.Focus();
        };
        SetPlanned(1);
        Rebuild();
    }

    /// <summary>Opens (or brings back) the single tasks window. The owner centres it when given.</summary>
    public static void ShowFor(FocusTaskBoard board, PomodoroTaskLink link, bool reduceAnimations, Window? owner = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(link);
        if (_open is { IsVisible: true })
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            WindowActivation.BringToFront(_open);
            _open.NewTaskBox.Focus();
            return;
        }

        var window = new FocusTasksWindow(new FocusTaskLinkActions(board, link), reduceAnimations);
        if (owner is not null) window.Owner = owner;
        _open = window;
        window.Show();
        WindowActivation.BringToFront(window);
        window.NewTaskBox.Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Island.Windows.Display.WindowAppearance.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private void OnNewTaskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddFromBox();
    }

    private void AddFromBox()
    {
        string title = NewTaskBox.Text;
        if (string.IsNullOrWhiteSpace(title)) return;
        try
        {
            _actions.Board.Add(title, _planned);
            NewTaskBox.Clear();
            SetPlanned(1);
            Rebuild();
        }
        catch (ArgumentException)
        {
            // A blank title is ignored by the guard above; keep the box usable.
        }
        catch (IOException)
        {
            Rebuild();
        }
    }

    private void SetPlanned(int value)
    {
        _planned = Math.Clamp(value, 1, 12);
        PlannedText.Text = _planned.ToString(CultureInfo.CurrentCulture);
        LessPlannedButton.IsEnabled = _planned > 1;
        MorePlannedButton.IsEnabled = _planned < 12;
    }

    private void UpdatePlaceholder() =>
        NewTaskPlaceholder.Visibility = string.IsNullOrEmpty(NewTaskBox.Text) ? Visibility.Visible : Visibility.Collapsed;

    private void OnBoardChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(OnBoardChanged));
            return;
        }

        Rebuild();
    }

    private void Rebuild()
    {
        FocusTaskBoard board = _actions.Board;
        bool available = board.IsAvailable;
        NewTaskBox.IsEnabled = available;
        AddButton.IsEnabled = available;

        BindingSummary.Text = board.Active is { } active
            ? $"Vinculada ao pomodoro: {active.Title}"
            : "Nenhuma tarefa vinculada ao pomodoro.";
        BindingSummary.Foreground = board.Active is null
            ? (Brush)FindResource("TextSecondaryBrush")
            : (Brush)FindResource("AccentOrangeBrush");

        ShowStatus(board);

        PendingList.Children.Clear();
        CompletedList.Children.Clear();

        IReadOnlyList<FocusTask> pending = board.Pending;
        foreach (FocusTask task in pending) PendingList.Children.Add(BuildRow(task, board, bound: task.Id == board.ActiveTaskId));
        EmptyState.Visibility = pending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingHeader.Text = pending.Count == 0 ? "EM ABERTO" : $"EM ABERTO · {pending.Count}";

        IReadOnlyList<FocusTask> completed = board.Completed;
        foreach (FocusTask task in completed) CompletedList.Children.Add(BuildRow(task, board, bound: false));
        CompletedHeader.Visibility = completed.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CompletedHeader.Text = $"CONCLUÍDAS · {completed.Count}";
    }

    private void ShowStatus(FocusTaskBoard board)
    {
        string? message = null;
        Brush brush = (Brush)FindResource("AccentOrangeBrush");
        if (!board.IsAvailable)
        {
            message = "Não foi possível ler as tarefas salvas. Os dados originais foram preservados e nenhuma alteração pode ser salva.";
            brush = (Brush)FindResource("MutedRedBrush");
        }
        else if (board.SaveError is not null)
        {
            message = "As tarefas desta sessão não puderam ser salvas no disco. Suas alterações continuam aqui até fechar o app.";
        }

        StatusBanner.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = message ?? string.Empty;
        StatusText.Foreground = brush;
    }

    private UIElement BuildRow(FocusTask task, FocusTaskBoard board, bool bound)
    {
        bool completed = task.IsCompleted;

        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Completion toggle: an empty ring opens the task, a green check closes it.
        var check = new Button
        {
            Style = (Style)FindResource("FocusTaskIconButtonStyle"),
            Width = 26,
            Height = 26,
            ToolTip = completed ? "Reabrir tarefa" : "Concluir tarefa",
        };
        System.Windows.Automation.AutomationProperties.SetName(check, completed ? $"Reabrir tarefa: {task.Title}" : $"Concluir tarefa: {task.Title}");
        var ring = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1.5),
            BorderBrush = completed ? (Brush)FindResource("AccentGreenBrush") : (Brush)FindResource("TextTertiaryBrush"),
            Background = completed ? (Brush)FindResource("AccentGreenBrush") : Brushes.Transparent,
            Child = completed
                ? new TextBlock
                {
                    Text = "✓",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                }
                : null,
        };
        check.Content = ring;
        check.Click += (_, _) => RunCompletionToggle(task, completed, board);
        row.Children.Add(check);

        // Title and detail.
        var labels = new StackPanel { Margin = new Thickness(6, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = task.Title,
            FontSize = 14,
            FontWeight = bound ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = completed ? (Brush)FindResource("TextSecondaryBrush") : (Brush)FindResource("TextPrimaryBrush"),
            TextDecorations = completed ? TextDecorations.Strikethrough : null,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        labels.Children.Add(new TextBlock
        {
            Text = Detail(task, bound),
            Margin = new Thickness(0, 3, 0, 0),
            FontSize = 11,
            Foreground = bound ? (Brush)FindResource("AccentOrangeBrush") : (Brush)FindResource("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(labels, 1);
        row.Children.Add(labels);

        // Planned pomodoros of a pending task: click to choose.
        if (!completed)
        {
            var planned = new Button
            {
                Style = (Style)FindResource("FocusTaskTextButtonStyle"),
                Content = new TextBlock
                {
                    Text = $"{task.PomodorosSpent}/{task.PlannedPomodoros}",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                },
                ToolTip = "Pomodoros previstos para esta tarefa",
                VerticalAlignment = VerticalAlignment.Center,
            };
            System.Windows.Automation.AutomationProperties.SetName(planned, $"Pomodoros previstos de {task.Title}");
            planned.Click += (_, _) => ShowPlannedMenu(planned, task, board);
            Grid.SetColumn(planned, 2);
            row.Children.Add(planned);
        }

        // Bind to the pomodoro (offered only while the task is pending and not already bound).
        if (!completed && !bound)
        {
            Button bind = IconButton("WidgetIcon.Link", "Vincular ao pomodoro", (Brush)FindResource("AccentOrangeBrush"),
                () => _actions.Link.Assign(task.Id));
            bind.Width = 30;
            bind.Height = 30;
            Grid.SetColumn(bind, 3);
            row.Children.Add(bind);
        }
        else if (bound)
        {
            var badge = new Border
            {
                Background = (Brush)FindResource("AccentOrangeBrush"),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "EM ANDAMENTO",
                    FontSize = 9,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                },
            };
            System.Windows.Automation.AutomationProperties.SetName(badge, $"Em andamento: {task.Title}");
            Grid.SetColumn(badge, 3);
            row.Children.Add(badge);
        }

        Button delete = IconButton("WidgetIcon.Close", "Apagar tarefa", (Brush)FindResource("TextSecondaryBrush"),
            () => _actions.Board.Delete(task.Id));
        Grid.SetColumn(delete, 4);
        row.Children.Add(delete);

        var card = new Border
        {
            Background = bound ? (Brush)FindResource("FocusTaskActiveBrush") : (Brush)FindResource("FocusTaskCardBrush"),
            BorderBrush = bound ? (Brush)FindResource("AccentOrangeBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(bound ? 1 : 0),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 8, 6, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = row,
        };
        return card;
    }

    private string Detail(FocusTask task, bool bound)
    {
        string counted = task.PomodorosSpent == 0
            ? $"0 de {task.PlannedPomodoros} pomodoro{(task.PlannedPomodoros == 1 ? string.Empty : "s")}"
            : $"{task.PomodorosSpent} de {task.PlannedPomodoros} pomodoro{(task.PlannedPomodoros == 1 ? string.Empty : "s")}";
        if (bound) return $"Em andamento · {counted}";
        if (task.IsCompleted && task.CompletedAt is { } when)
            return $"Concluída {RelativeDay(when)} às {when.ToLocalTime():HH:mm}";
        return counted;
    }

    private static string RelativeDay(DateTimeOffset when)
    {
        DateOnly day = DateOnly.FromDateTime(when.LocalDateTime);
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (day == today) return "hoje";
        if (day == today.AddDays(-1)) return "ontem";
        return "em " + when.ToLocalTime().ToString("dd/MM", CultureInfo.CurrentCulture);
    }

    private void RunCompletionToggle(FocusTask task, bool wasCompleted, FocusTaskBoard board)
    {
        try
        {
            if (wasCompleted) board.Reopen(task.Id);
            else _actions.Link.CompleteTask(task.Id);
        }
        catch (IOException)
        {
            Rebuild();
        }
    }

    private void ShowPlannedMenu(Button anchor, FocusTask task, FocusTaskBoard board)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (int value in new[] { 1, 2, 3, 4, 5, 6, 8, 10, 12 })
        {
            int planned = value;
            var item = new MenuItem
            {
                Header = planned == 1 ? "1 pomodoro" : $"{planned} pomodoros",
                IsChecked = planned == task.PlannedPomodoros,
                IsCheckable = true,
            };
            item.Click += (_, _) =>
            {
                try { board.SetPlannedPomodoros(task.Id, planned); }
                catch (IOException) { Rebuild(); }
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private Button IconButton(string geometryKey, string tooltip, Brush brush, Action action)
    {
        var button = new Button
        {
            Style = (Style)FindResource("FocusTaskIconButtonStyle"),
            ToolTip = tooltip,
            Content = new Path
            {
                Data = (Geometry)FindResource(geometryKey),
                Stroke = brush,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
            },
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => action();
        return button;
    }

    private void PlayEntrance()
    {
        if (_reduceAnimations)
        {
            Surface.Opacity = 1;
            SurfaceTranslation.Y = 0;
            return;
        }

        Surface.Opacity = 0;
        SurfaceTranslation.Y = 8;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        Surface.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(190)) { EasingFunction = easing });
        SurfaceTranslation.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = easing });
    }
}

/// <summary>What the tasks window needs: the board and the link that binds a task to the pomodoro.</summary>
public sealed record FocusTaskLinkActions(FocusTaskBoard Board, PomodoroTaskLink Link);
