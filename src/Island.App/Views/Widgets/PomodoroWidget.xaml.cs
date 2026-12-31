using System.Globalization;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Shell;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Configuration;
using Island.Core.Pomodoro;
using Island.Core.Tasks;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;

namespace Island.App.Views.Widgets;

/// <summary>
/// Pomodoro widget (300 x 152). Phase pills (Pré, Focus, Break and Angry) on the left and a stepper on the right
/// (− N + pomodoros, 1 to 24, normally usable while stopped or running). Below
/// them a plan track (one segment per pomodoro, filled as the plan advances) and a forecast of when the plan ends
/// ("até 15:30 · 1h30"). Then a minute ruler (editable only while stopped, without a plan and outside Pré), play/pause,
/// sound toggle, reset and the remaining time. Pré is a fixed 5-minute preparation before studying; it is started alone,
/// never as part of a plan. The Angry pill selects a protected plan of the chosen pomodoros. Play starts it: distractions
/// are blocked in focus and through the break, except that Twitter/X and Instagram open in the final minute of a running
/// break. The timer cannot be paused, reset,
/// shortened or edited during the Angry session; Start remains available for manual phases. The unlock dialog opens only
/// during a locked focus. A plan owns its phase, so the Focus and Break pills and the ruler dim until it ends. The forecast
/// clock refreshes every 15 s while the timer is stopped.
/// The clock button schedules a start (a clock time, Focus or Angry, and a count) through <see cref="ScheduleWindow"/>;
/// while a start is pending and nothing runs, the forecast shows its time instead ("às 14:30 · Focus ×4"). The clock
/// button dims while locked and then ignores clicks.
/// Everything reads the core timer; the widget adds only the forecast ticker. Timer changes arrive on arbitrary threads
/// and are coalesced onto the UI thread, where the text is updated only when it changed.
/// </summary>
public partial class PomodoroWidget : UserControl
{
    private static readonly Brush Orange = Frozen(0xFF, 0x9F, 0x0A, 0xFF);
    private static readonly Brush OrangeSoft = Frozen(0xFF, 0x9F, 0x0A, 0x33);
    private static readonly Brush Red = Frozen(0xFF, 0x45, 0x3A, 0xFF);
    private static readonly Brush RedSoft = Frozen(0xFF, 0x45, 0x3A, 0x33);
    private static readonly Brush Chip = Frozen(0x2C, 0x2C, 0x2E, 0xFF);
    private static readonly Brush Grey = Frozen(0xA1, 0xA1, 0xA6, 0xFF);
    private static readonly Brush White = Frozen(0xF2, 0xF2, 0xF7, 0xFF);
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly TimeSpan ForecastInterval = TimeSpan.FromSeconds(15);

    private readonly ShelfContext _ctx;
    private readonly UiSignal _signal;
    private string _shownTime = string.Empty;
    private bool _subscribed;
    private bool _angrySelected;
    private bool? _shownLocked;
    private int _shownCycles = -1;
    private string _shownForecast = string.Empty;
    private Brush? _shownScheduleBrush;
    private bool _warningAnimated;
    private bool _dirty;
    private DispatcherTimer? _forecastTimer;

    public PomodoroWidget(ShelfContext ctx)
    {
        InitializeComponent();
        _ctx = ctx;
        _signal = new UiSignal(Dispatcher, Refresh);

        PrepPill.LabelText = "Pré";
        FocusPill.LabelText = "Focus";
        BreakPill.LabelText = "Break";
        PrepPill.LabelBrush = Grey;
        FocusPill.LabelBrush = Grey;
        BreakPill.LabelBrush = Grey;
        PrepPill.Background = Chip;
        FocusPill.Background = Chip;
        BreakPill.Background = Chip;
        PrepPill.Click += () => SelectPhase(PomodoroPhase.Prep);
        FocusPill.Click += () => SelectPhase(PomodoroPhase.Focus);
        BreakPill.Click += () => SelectPhase(PomodoroPhase.Break);

        AngryPill.LabelText = "Angry";
        AngryPill.LabelBrush = Grey;
        AngryPill.Background = Chip;
        AngryPill.Click += OnAngryClicked;
        AngryPill.MouseRightButtonUp += OnAngryPillRightClicked;

        Stepper.Stepped += OnStepped;

        PlayButton.Click += OnPlayClicked;
        ResetButton.Click += ConfirmReset;
        PhaseActionsButton.Click += ShowPhaseActions;
        ScheduleButton.Click += OnScheduleClicked;
        SessionSetupButton.Click += () => { PomodoroSessionWindow.ShowFor(_ctx); Refresh(); };
        SoundButton.Click += ToggleSound;
        SessionSummaryText.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenTasksWindow(); };
        TaskDoneButton.Click += CompleteTask;
        TaskNextButton.Click += KeepTaskForNextPomodoro;

        // Live drag: the timer's duration follows the ruler; release stores it in the settings for the phase.
        Ruler.ValueDragged += minutes => _ctx.Pomodoro.SetMinutes(minutes);
        Ruler.ValueCommitted += PersistMinutes;

        Loaded += (_, _) => Subscribe();
        Unloaded += (_, _) => Unsubscribe();
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
    }

    private void Subscribe()
    {
        if (_subscribed) return;

        _ctx.Pomodoro.Changed += OnPomodoroChanged;
        _ctx.Angry.LockChanged += OnLockChanged;
        _ctx.Schedule.Changed += OnScheduleChanged;
        if (_ctx.FocusTasks is { } tasks)
        {
            tasks.Board.Changed += OnTasksChanged;
            tasks.ReviewRequested += OnTaskReviewChanged;
            tasks.ReviewResolved += OnTaskReviewResolved;
        }
        _subscribed = true;
        AngryPill.ToolTip = DesktopTooltip(AngryDesktopLock.ParseDesktopId(_ctx.Settings().PomodoroAngryDesktopId));
        _forecastTimer ??= CreateForecastTimer();
        _dirty = true;
        Refresh();
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;

        _ctx.Pomodoro.Changed -= OnPomodoroChanged;
        _ctx.Angry.LockChanged -= OnLockChanged;
        _ctx.Schedule.Changed -= OnScheduleChanged;
        if (_ctx.FocusTasks is { } tasks)
        {
            tasks.Board.Changed -= OnTasksChanged;
            tasks.ReviewRequested -= OnTaskReviewChanged;
            tasks.ReviewResolved -= OnTaskReviewResolved;
        }
        _subscribed = false;
        _forecastTimer?.Stop();
        StopWarningAnimation();
    }

    private void OnVisibilityChanged()
    {
        if (!_subscribed) return;
        if (IsVisible)
        {
            if (_dirty) Refresh();
            else SyncForecastAndWarning();
        }
        else
        {
            _forecastTimer?.Stop();
            StopWarningAnimation();
        }
    }

    private void StopWarningAnimation()
    {
        if (!_warningAnimated) return;
        SessionSummary.BeginAnimation(OpacityProperty, null);
        _warningAnimated = false;
    }

    private void SyncForecastAndWarning()
    {
        PomodoroTimer timer = _ctx.Pomodoro;
        if (_forecastTimer is not null)
        {
            bool wantTicks = _subscribed && IsLoaded && IsVisible && !timer.IsRunning;
            if (wantTicks && !_forecastTimer.IsEnabled) _forecastTimer.Start();
            else if (!wantTicks && _forecastTimer.IsEnabled) _forecastTimer.Stop();
        }

        FocusTaskReview? review = _ctx.FocusTasks?.PendingReview;
        FocusTask? task = review?.Task ?? _ctx.FocusTasks?.ActiveTask;
        bool warning = timer.IsPreparingForBreak && review is null && task is null;
        bool animate = warning && !_ctx.Settings().ReduceAnimations && SystemParameters.ClientAreaAnimation && IsLoaded && IsVisible;
        if (animate == _warningAnimated) return;
        _warningAnimated = animate;
        SessionSummary.BeginAnimation(OpacityProperty, animate
            ? new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(1.2)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    /// <summary>Arbitrary thread.</summary>
    private void OnPomodoroChanged() => SignalRefresh();

    /// <summary>Arbitrary thread.</summary>
    private void OnLockChanged() => SignalRefresh();

    /// <summary>Arbitrary thread.</summary>
    private void OnScheduleChanged() => SignalRefresh();

    /// <summary>Arbitrary thread.</summary>
    private void OnTasksChanged() => SignalRefresh();

    /// <summary>Arbitrary thread.</summary>
    private void OnTaskReviewChanged(FocusTaskReview review) => SignalRefresh();

    /// <summary>Arbitrary thread.</summary>
    private void OnTaskReviewResolved() => SignalRefresh();

    private void SignalRefresh()
    {
        _dirty = true;
        if (Dispatcher.CheckAccess() && !IsVisible) return;
        _signal.Signal();
    }

    /// <summary>Ticks the forecast clock while the timer is stopped; a running timer already refreshes on every change.</summary>
    private DispatcherTimer CreateForecastTimer()
    {
        var timer = new DispatcherTimer { Interval = ForecastInterval };
        timer.Tick += (_, _) => Refresh();
        return timer;
    }

    private void Refresh()
    {
        // When subscribed and hidden on the UI thread, defer UI updates until the widget becomes visible again.
        if (_subscribed && !IsVisible)
        {
            _dirty = true;
            _forecastTimer?.Stop();
            StopWarningAnimation();
            return;
        }
        _dirty = false;

        PomodoroTimer timer = _ctx.Pomodoro;
        IslandSettings settings = _ctx.Settings();
        bool running = timer.IsRunning;
        bool locked = _ctx.Angry.IsLocked;
        bool sessionActive = _ctx.Angry.IsSessionActive;
        bool planActive = timer.PlanActive;
        PomodoroPhase phase = timer.Phase;

        string time = FormatRemaining(timer.Remaining);
        if (time != _shownTime)
        {
            _shownTime = time;
            TimeText.Text = time;
        }

        if (locked != _shownLocked)
        {
            _shownLocked = locked;
            TimeText.Foreground = locked ? Red : Orange;
        }

        // The stepper and the track share the count: the plan's total while it runs, otherwise the setting.
        bool reduce = settings.ReduceAnimations;
        int cycles = planActive ? timer.TotalCycles : settings.PomodoroCycles;
        Stepper.Accent = planActive;
        Stepper.ReduceMotion = reduce;
        Stepper.CanDecrease = !sessionActive && (planActive ? timer.TotalCycles > timer.Cycle : cycles > PomodoroTimer.MinCycles);
        Stepper.CanIncrease = !sessionActive && cycles < PomodoroTimer.MaxCycles;
        Track.Accent = planActive;
        Track.Angry = sessionActive;
        Track.ReduceMotion = reduce;
        if (cycles != _shownCycles)
        {
            _shownCycles = cycles;
            Stepper.Value = cycles;
            Track.Total = cycles;
        }
        Track.Progress = planActive ? PlanProgress(timer) : 0.0;

        ScheduledStart? pending = _ctx.Schedule.Pending;
        RefreshForecast(timer, settings, planActive, pending);

        ApplyPill(PrepPill, phase == PomodoroPhase.Prep && !locked);
        ApplyPill(FocusPill, phase == PomodoroPhase.Focus && !locked);
        ApplyPill(BreakPill, phase == PomodoroPhase.Break && !locked);
        ApplyAngryPill(locked, sessionActive, _angrySelected);

        // Angry keeps its timer and cycle count intact through breaks too. Start remains available for a manually
        // advanced phase, while Pause, Reset and plan edits stay disabled until the session ends.
        bool phaseLocked = locked || planActive || phase == PomodoroPhase.FreeFocus;
        PrepPill.Opacity = phaseLocked || settings.PomodoroPrepMinutes == 0 ? 0.4 : 1.0;
        PrepPill.ToolTip = settings.PomodoroPrepMinutes == 0 ? "Preparo desativado na sessão" : "Preparo";
        FocusPill.Opacity = phaseLocked ? 0.4 : 1.0;
        BreakPill.Opacity = phaseLocked ? 0.4 : 1.0;
        double dim = locked || (sessionActive && running) ? 0.4 : 1.0;
        PlayButton.Opacity = dim;
        PlayButton.IsEnabled = !(sessionActive && running);
        ResetButton.Opacity = sessionActive ? 0.4 : 1.0;
        ResetButton.IsEnabled = !sessionActive;
        // Schedule settings remain available during Angry so the user can pause or change future blocks.
        ScheduleButton.Opacity = 1.0;

        // A pending scheduled start colours the clock icon: orange for Focus, red for Angry.
        Brush scheduleBrush = pending is null ? Grey
            : pending.Mode == ScheduledStartMode.Angry ? Red : Orange;
        if (!ReferenceEquals(scheduleBrush, _shownScheduleBrush))
        {
            _shownScheduleBrush = scheduleBrush;
            ScheduleButton.IconBrush = scheduleBrush;
        }

        PlayButton.IsAltShown = running;
        // Outside Angry, Reset cancels a running or paused phase, plan, or phase waiting to start.
        bool canCancel = running || planActive || timer.IsAwaitingNextPhase || phase == PomodoroPhase.FreeFocus || timer.Remaining < timer.PhaseDuration;
        ResetButton.IsAltShown = canCancel;
        ResetButton.ToolTip = sessionActive ? "O Angry não pode ser cancelado" : canCancel ? "Cancelar pomodoro" : "Redefinir";
        SoundButton.IsAltShown = !settings.PomodoroSound;

        int minutes = (int)Math.Round(timer.PhaseDuration.TotalMinutes);
        Ruler.Value = Math.Clamp(minutes, MinuteRuler.MinMinutes, MinuteRuler.MaxMinutes);
        // Pré has its fixed length, so the ruler must not write to the break setting through PersistMinutes.
        bool rulerFixed = running || locked || planActive || phase == PomodoroPhase.Prep || phase == PomodoroPhase.FreeFocus;
        Ruler.Editable = !rulerFixed;
        Ruler.Opacity = rulerFixed ? 0.4 : 1.0;
        RefreshSessionSummary(timer, settings, running, planActive);

        // The forecast clock only needs ticking while the widget is on screen and stopped; a running timer refreshes on every change.
        if (_forecastTimer is not null)
        {
            bool wantTicks = _subscribed && IsLoaded && IsVisible && !running;
            if (wantTicks && !_forecastTimer.IsEnabled) _forecastTimer.Start();
            else if (!wantTicks && _forecastTimer.IsEnabled) _forecastTimer.Stop();
        }
    }

    private void RefreshSessionSummary(PomodoroTimer timer, IslandSettings settings, bool running, bool planActive)
    {
        PomodoroTaskLink? link = _ctx.FocusTasks;
        FocusTaskReview? review = link?.PendingReview;
        FocusTask? task = review?.Task ?? link?.ActiveTask;
        bool active = running || planActive || timer.Phase == PomodoroPhase.FreeFocus || timer.IsAwaitingNextPhase;

        string goal = running || planActive || timer.Phase == PomodoroPhase.FreeFocus || timer.Remaining < timer.PhaseDuration || timer.IsAwaitingNextPhase
            ? timer.SessionGoal : settings.PomodoroGoal;
        SessionNameText.Text = goal;
        SessionNameText.ToolTip = string.IsNullOrWhiteSpace(goal) ? null : goal;
        // The full goal is already shown in the session summary above. Keep the control row clear of the clock.
        SessionNameText.Visibility = Visibility.Collapsed;
        TimeText.ToolTip = string.IsNullOrWhiteSpace(goal) ? null : goal;
        bool warning = timer.IsPreparingForBreak && review is null && task is null;
        bool show = active || task is not null || !string.IsNullOrWhiteSpace(goal);
        Ruler.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SessionSummary.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var profile = settings.PomodoroProfiles.FirstOrDefault(p => p.Id == settings.PomodoroProfileId);
        bool reviewPending = review is not null;
        TaskActions.Visibility = task is null ? Visibility.Collapsed : Visibility.Visible;
        TaskNextButton.Visibility = reviewPending ? Visibility.Visible : Visibility.Collapsed;
        TaskDoneButton.ToolTip = reviewPending ? "Sim, concluí a tarefa" : "Concluir a tarefa agora";

        // The task of the pomodoro takes the summary while one is bound; the review asks its question right here.
        if (review is not null)
        {
            SessionProfileText.Text = "CONCLUIU ESTA TAREFA?";
            SessionGoalText.Text = review.Task.Title;
        }
        else if (task is not null)
        {
            SessionProfileText.Text = active
                ? $"TAREFA EM ANDAMENTO · {task.PomodorosSpent}/{task.PlannedPomodoros}"
                : $"TAREFA VINCULADA · {task.PomodorosSpent}/{task.PlannedPomodoros}";
            SessionGoalText.Text = task.Title;
        }
        else if (warning)
        {
            SessionProfileText.Text = "PAUSA EM INSTANTES";
            SessionGoalText.Text = "Conclua seu raciocínio…";
        }
        else
        {
            SessionProfileText.Text = timer.IsAwaitingNextPhase ? "AGUARDANDO INICIAR" : (profile?.Name ?? "Personalizado").ToUpperInvariant();
            SessionGoalText.Text = !string.IsNullOrWhiteSpace(goal) ? goal : timer.IsAwaitingNextPhase ? "Clique em ▶ para continuar"
                : timer.Phase == PomodoroPhase.Break ? "Uma pausa para respirar" : "Foco em andamento";
        }

        SessionSummary.ToolTip = task is null ? goal : $"Tarefa: {task.Title} · clique para abrir as tarefas";
        SessionSummary.Background = warning || reviewPending ? OrangeSoft : null;
        PlayButton.ToolTip = timer.IsAwaitingNextPhase ? "Iniciar próxima etapa" : running ? "Pausar" : "Iniciar";
        bool animate = warning && !settings.ReduceAnimations && SystemParameters.ClientAreaAnimation && IsLoaded && IsVisible;
        if (animate == _warningAnimated) return;
        _warningAnimated = animate;
        SessionSummary.BeginAnimation(OpacityProperty, animate
            ? new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(1.2)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    /// <summary>Opens the tasks of the focus, centred on the island's window.</summary>
    private void OpenTasksWindow()
    {
        if (_ctx.FocusTasks is not { } link) return;
        FocusTasksWindow.ShowFor(link.Board, link, _ctx.Settings().ReduceAnimations, Window.GetWindow(this));
        Refresh();
    }

    /// <summary>The green check of the summary: completes the task of the pomodoro (or the reviewed one).</summary>
    private void CompleteTask()
    {
        if (_ctx.FocusTasks is not { } link) return;
        Guid? id = link.PendingReview?.Task.Id ?? link.ActiveTask?.Id;
        if (id is { } taskId) link.CompleteTask(taskId);
        Refresh();
    }

    /// <summary>The arrow of the summary: answers the review by keeping the task for the next pomodoro.</summary>
    private void KeepTaskForNextPomodoro()
    {
        if (_ctx.FocusTasks is not { } link) return;
        link.KeepForNextPomodoro();
        Refresh();
    }

    /// <summary>Completed pomodoros plus the fraction of the current one (a pomodoro is focus plus break).</summary>
    private static double PlanProgress(PomodoroTimer timer)
    {
        var state = timer.Capture();
        double focus = Math.Max(1, state.PlanFocusDuration.TotalMinutes);
        double rest = Math.Max(1, timer.Phase == PomodoroPhase.Break ? timer.PhaseDuration.TotalMinutes : timer.PlanBreakDuration.TotalMinutes);
        double cycle = focus + rest;
        double elapsed = Math.Clamp((timer.PhaseDuration - timer.Remaining).TotalMinutes, 0.0, timer.PhaseDuration.TotalMinutes);

        double within = timer.Phase switch
        {
            PomodoroPhase.Focus => elapsed,
            PomodoroPhase.Break => focus + elapsed,
            _ => 0.0,
        };
        return Math.Clamp((timer.Cycle - 1) + within / cycle, 0.0, timer.TotalCycles);
    }

    /// <summary>
    /// "até 15:30 · 1h30": the clock time the remaining work ends and its length. Rebuilt only when the text changes.
    /// Shows "—" when there is no work left.
    /// </summary>
    private void RefreshForecast(PomodoroTimer timer, IslandSettings settings, bool planActive, ScheduledStart? pending)
    {
        if (timer.Phase == PomodoroPhase.FreeFocus)
        {
            if (_shownForecast != "free")
            {
                _shownForecast = "free";
                ForecastText.Inlines.Clear();
                ForecastText.Inlines.Add(new Run("Foco livre") { Foreground = Grey });
            }
            return;
        }
        // A pending start shows its own time while nothing runs; otherwise the forecast of the work left.
        bool showSchedule = pending is not null && !timer.IsRunning && !planActive;
        TimeSpan rest = showSchedule ? TimeSpan.Zero : timer.TimeToFinish(settings.PomodoroCycles);
        string key;
        if (showSchedule)
        {
            string at = pending!.At.ToLocalTime().ToString("HH:mm", PtBr);
            string label = (pending.Mode == ScheduledStartMode.Angry ? "Angry" : "Focus") + " ×" + pending.Cycles;
            key = $"às {at}|{label}|scheduled";
        }
        else if (rest <= TimeSpan.Zero)
        {
            key = "—";
        }
        else
        {
            // Manual steps still show their end time; the note says the plan waits for Start between phases.
            string clock = (DateTime.Now + rest).ToString("HH:mm", PtBr);
            string note = planActive && !timer.AutoAdvance ? " · manual" : string.Empty;
            key = $"{clock}|{FormatDuration(rest)}{note}|{planActive}";
        }

        if (key == _shownForecast) return;
        _shownForecast = key;

        ForecastText.Inlines.Clear();
        if (showSchedule)
        {
            bool angry = pending!.Mode == ScheduledStartMode.Angry;
            string at = pending.At.ToLocalTime().ToString("HH:mm", PtBr);
            string label = (angry ? "Angry" : "Focus") + " ×" + pending.Cycles;
            ForecastText.Inlines.Add(new Run("às ") { Foreground = Grey });
            ForecastText.Inlines.Add(new Run(at)
            {
                Foreground = angry ? Red : Orange,
                FontWeight = System.Windows.FontWeights.SemiBold,
            });
            ForecastText.Inlines.Add(new Run(" · " + label) { Foreground = Grey });
            return;
        }
        if (rest <= TimeSpan.Zero)
        {
            ForecastText.Inlines.Add(new Run("—") { Foreground = Grey });
            return;
        }

        string[] parts = key.Split('|');
        ForecastText.Inlines.Add(new Run("até ") { Foreground = Grey });
        ForecastText.Inlines.Add(new Run(parts[0])
        {
            Foreground = planActive ? Orange : White,
            FontWeight = System.Windows.FontWeights.SemiBold,
        });
        ForecastText.Inlines.Add(new Run(" · " + parts[1]) { Foreground = Grey });
    }

    /// <summary>"45 min" under an hour, "2h" on the hour, otherwise "1h30".</summary>
    private static string FormatDuration(TimeSpan span)
    {
        int minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
        int hours = minutes / 60;
        int rest = minutes % 60;
        if (hours == 0) return $"{rest} min";
        return rest == 0 ? $"{hours}h" : $"{hours}h{rest:00}";
    }

    /// <summary>Opens schedule management, including future weekly blocks, even during a locked session.</summary>
    private void OnScheduleClicked()
    {
        IslandSettings settings = _ctx.Settings();
        ScheduleWindow.ShowFor(_ctx.Schedule, settings.PomodoroFocusMinutes, settings.PomodoroBreakMinutes, _ctx.WeeklySchedule);
    }

    private void ConfirmReset()
    {
        var timer = _ctx.Pomodoro;
        if (_ctx.Angry.IsSessionActive) return;
        bool active = timer.IsRunning || timer.PlanActive || timer.IsAwaitingNextPhase || timer.Phase == PomodoroPhase.FreeFocus || timer.Remaining < timer.PhaseDuration;
        if (active && System.Windows.MessageBox.Show("Cancelar a sessão atual e perder seu progresso?", "Cancelar Pomodoro",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        timer.Reset();
    }

    private void ShowPhaseActions()
    {
        var timer = _ctx.Pomodoro;
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = PhaseActionsButton };
        void Add(string label, bool enabled, Action action)
        {
            var item = new System.Windows.Controls.MenuItem { Header = label, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        bool editable = !_ctx.Angry.IsSessionActive && !timer.IsAwaitingNextPhase && timer.Phase != PomodoroPhase.FreeFocus;
        Add("Acrescentar 5 minutos", editable, () => timer.AdjustMinutes(5));
        Add("Retirar 5 minutos", editable, () => timer.AdjustMinutes(-5));
        Add("Acrescentar 1 minuto", editable, () => timer.AdjustMinutes(1));
        Add("Retirar 1 minuto", editable, () => timer.AdjustMinutes(-1));
        Add("Pular etapa", !_ctx.Angry.IsSessionActive && timer.PlanActive, () => timer.SkipPhase());
        bool fresh = !timer.IsRunning && !timer.PlanActive && !timer.IsAwaitingNextPhase && timer.Phase != PomodoroPhase.FreeFocus && timer.Remaining == timer.PhaseDuration;
        Add("Iniciar foco livre", fresh && !_ctx.Angry.IsSessionActive, () => { _angrySelected = false; timer.StartFreeFocus(); });
        Add("Encerrar e registrar foco livre", timer.Phase == PomodoroPhase.FreeFocus && !_ctx.Angry.IsSessionActive, FinishFreeFocus);
        Add("Tempo de foco livre hoje", !_ctx.Angry.IsSessionActive, ShowFreeFocusTotal);

        // Tarefas do foco: bind (also mid-focus), complete, carry to the next pomodoro and unbind.
        if (_ctx.FocusTasks is { } tasks)
        {
            menu.Items.Add(new System.Windows.Controls.Separator());
            var bindMenu = new System.Windows.Controls.MenuItem { Header = "Vincular tarefa ao pomodoro" };
            IReadOnlyList<FocusTask> pending = tasks.Board.Pending;
            if (pending.Count == 0)
            {
                bindMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = "Nenhuma tarefa em aberto", IsEnabled = false });
            }
            else
            {
                foreach (FocusTask task in pending.Take(8))
                {
                    Guid id = task.Id;
                    var item = new System.Windows.Controls.MenuItem
                    {
                        Header = task.Title,
                        IsCheckable = true,
                        IsChecked = tasks.Board.ActiveTaskId == id,
                    };
                    item.Click += (_, _) => tasks.Assign(id);
                    bindMenu.Items.Add(item);
                }
            }

            bindMenu.Items.Add(new System.Windows.Controls.Separator());
            var open = new System.Windows.Controls.MenuItem { Header = "Criar ou editar tarefas…" };
            open.Click += (_, _) => OpenTasksWindow();
            bindMenu.Items.Add(open);
            menu.Items.Add(bindMenu);

            Add("Concluir tarefa do pomodoro", tasks.ActiveTask is not null || tasks.PendingReview is not null, CompleteTask);
            Add("Passar tarefa para o próximo pomodoro", tasks.PendingReview is not null, KeepTaskForNextPomodoro);
            Add("Não concluída: deixar na lista", tasks.PendingReview is not null,
                () => tasks.ReleaseReview());
            Add("Desvincular tarefa do pomodoro", tasks.Board.ActiveTaskId is not null, () => tasks.UnassignTask());
        }

        menu.IsOpen = true;
    }

    private static Island.Windows.Pomodoro.PomodoroFreeFocusStore FreeFocusStore() => new(Island.Windows.Shell.AppPaths.DataFile("pomodoro-free-focus.json"));

    private void FinishFreeFocus()
    {
        var timer = _ctx.Pomodoro;
        if (timer.Phase != PomodoroPhase.FreeFocus) return;
        timer.Pause();
        var elapsed = timer.Remaining;
        if (!FreeFocusStore().Record(timer.FreeFocusId, DateOnly.FromDateTime(DateTime.Now), timer.FreeFocusProfileId, elapsed, out var total))
        {
            System.Windows.MessageBox.Show("Não foi possível registrar o foco. A sessão continua pausada para você tentar novamente.", "Foco livre");
            return;
        }
        timer.Reset();
        System.Windows.MessageBox.Show($"Sessão: {FormatRemaining(elapsed)}\nTotal de hoje neste perfil: {FormatRemaining(total)}", "Foco livre registrado");
    }

    private void ShowFreeFocusTotal()
    {
        if (FreeFocusStore().TryTotal(DateOnly.FromDateTime(DateTime.Now), _ctx.Settings().PomodoroProfileId, out var total))
            System.Windows.MessageBox.Show($"Tempo registrado hoje neste perfil: {FormatRemaining(total)}", "Foco livre");
        else System.Windows.MessageBox.Show("Não foi possível ler os dados de foco livre.", "Foco livre");
    }

    /// <summary>Phase pills are ignored during a plan: the plan decides the phase. Choosing one clears Angry selection.</summary>
    private void SelectPhase(PomodoroPhase phase)
    {
        if (_ctx.Pomodoro.PlanActive || _ctx.Pomodoro.Phase == PomodoroPhase.FreeFocus) return;
        if (phase == PomodoroPhase.Prep && _ctx.Settings().PomodoroPrepMinutes == 0) return;

        _angrySelected = false;
        _ctx.Pomodoro.SetPhase(phase);
        Refresh();
    }

    /// <summary>
    /// A locked focus can open the early-exit dialog. During a free break, clicking Angry keeps the session active.
    /// Otherwise selects Angry; the Play button starts the locked plan.
    /// </summary>
    private void OnAngryClicked()
    {
        if (_ctx.Pomodoro.Phase == PomodoroPhase.FreeFocus) return;
        if (_ctx.Angry.IsSessionActive)
        {
            if (_ctx.Angry.IsLocked) UnlockWindow.ShowFor(_ctx.Angry);
        }
        else
        {
            _angrySelected = true;
            Refresh();
        }
    }

    /// <summary>
    /// Right-click on Angry: picks the Windows virtual desktop the Angry focus is held on. Works outside a session too;
    /// the choice applies when the next Angry focus locks.
    /// </summary>
    private void OnAngryPillRightClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Guid? chosen = AngryDesktopLock.ParseDesktopId(_ctx.Settings().PomodoroAngryDesktopId);

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = AngryPill,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
        };
        var none = new System.Windows.Controls.MenuItem { Header = "Sem área fixa", IsCheckable = true, IsChecked = chosen is null };
        none.Click += (_, _) => SetAngryDesktop(null);
        menu.Items.Add(none);

        IReadOnlyList<VirtualDesktopInfo>? desktops = _ctx.Desktops?.GetDesktops();
        if (desktops is not { Count: > 0 })
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "Áreas de trabalho indisponíveis", IsEnabled = false });
        }
        else
        {
            foreach (VirtualDesktopInfo desktop in desktops)
            {
                Guid id = desktop.Id;
                var item = new System.Windows.Controls.MenuItem { Header = desktop.Name, IsCheckable = true, IsChecked = id == chosen };
                item.Click += (_, _) => SetAngryDesktop(id);
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }

    private void SetAngryDesktop(Guid? desktopId)
    {
        _ctx.AngryDesktop?.SetTargetDesktop(desktopId);
        _ctx.ApplySettings(_ctx.Settings() with { PomodoroAngryDesktopId = AngryDesktopLock.FormatDesktopId(desktopId) });
        AngryPill.ToolTip = DesktopTooltip(desktopId);
        if (desktopId is not null) PulseAngryPill();
        Refresh();
    }

    /// <summary>Reads the desktop list only when a desktop is chosen, so a widget without one never touches the shell.</summary>
    private string DesktopTooltip(Guid? desktopId)
    {
        if (desktopId is null) return "Angry: clique direito para escolher a área de trabalho";
        string? name = _ctx.Desktops?.GetDesktops().FirstOrDefault(d => d.Id == desktopId)?.Name;
        return name is null ? "Angry: área de trabalho indisponível" : $"Angry fixo em {name}";
    }

    /// <summary>One-shot fade of the Angry pill when a desktop is chosen. Plays once, and not at all when animations are reduced.</summary>
    private void PulseAngryPill()
    {
        if (_ctx.Settings().ReduceAnimations || !SystemParameters.ClientAreaAnimation) return;
        AngryPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private void OnPlayClicked()
    {
        if (_angrySelected)
        {
            _angrySelected = false;
            _ctx.Angry.Engage(_ctx.Settings().PomodoroCycles);
            Refresh();
            return;
        }

        _ctx.Pomodoro.Play(_ctx.Settings().PomodoroCycles);
    }

    /// <summary>
    /// − / + (and the wheel): during a plan the plan's total changes live and the setting follows it. Otherwise the
    /// setting changes within 1 to 24. Allowed while running and while locked.
    /// </summary>
    private void OnStepped(int delta)
    {
        PomodoroTimer timer = _ctx.Pomodoro;
        IslandSettings settings = _ctx.Settings();
        if (timer.PlanActive)
        {
            if (timer.SetPlanTotal(timer.TotalCycles + delta))
            {
                _ctx.ApplySettings(settings with { PomodoroCycles = timer.TotalCycles });
            }
        }
        else
        {
            int cycles = Math.Clamp(settings.PomodoroCycles + delta, PomodoroTimer.MinCycles, PomodoroTimer.MaxCycles);
            if (cycles != settings.PomodoroCycles) _ctx.ApplySettings(settings with { PomodoroCycles = cycles });
        }
        Refresh();
    }

    private void ToggleSound()
    {
        IslandSettings settings = _ctx.Settings();
        _ctx.ApplySettings(settings with { PomodoroSound = !settings.PomodoroSound });
        Refresh();
    }

    private void PersistMinutes(int minutes)
    {
        IslandSettings settings = _ctx.Settings();
        IslandSettings updated = _ctx.Pomodoro.Phase == PomodoroPhase.Focus
            ? settings with { PomodoroFocusMinutes = minutes }
            : settings with { PomodoroBreakMinutes = minutes };
        _ctx.ApplySettings(updated);
    }

    private static void ApplyPill(Island.App.Widgets.ShelfButton pill, bool selected)
    {
        pill.Background = selected ? OrangeSoft : Chip;
        pill.LabelBrush = selected ? Orange : Grey;
    }

    /// <summary>Selected or locked: red soft background. Active session or selected mode: red label.</summary>
    private void ApplyAngryPill(bool locked, bool sessionActive, bool selected)
    {
        AngryPill.Background = locked || selected ? RedSoft : Chip;
        AngryPill.LabelBrush = sessionActive || selected ? Red : Grey;
    }

    /// <summary>mm:ss, rounded up so the display reads 00:00 only when the phase has ended.</summary>
    private static string FormatRemaining(TimeSpan remaining)
    {
        long seconds = (long)Math.Ceiling(Math.Max(0.0, remaining.TotalSeconds));
        return $"{seconds / 60:00}:{seconds % 60:00}";
    }

    private static Brush Frozen(byte r, byte g, byte b, byte a)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
