using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Island.App.Animations;
using Island.App.ViewModels;
using Island.Core.Configuration;
using Island.Core.Models;
using Island.Windows.Display;
using Island.Windows.Shell;

namespace Island.App.Shell;

/// <summary>
/// Borderless, transparent, non-activating overlay that hosts the island. The window is a fixed 1120 x 330 DIP
/// canvas (wide enough for the widest shelf); only the island shape takes input.
/// </summary>
public partial class IslandWindow : System.Windows.Window
{
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int WmClose = 0x0010;
    private const int WmEndSession = 0x0016;
    private const int WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;

    private readonly IslandViewModel _vm;
    private readonly MonitorService _monitors;
    private readonly Func<IslandSettings> _settings;
    private readonly IslandTransitions _transitions;
    private readonly IslandContextMenu _menu;
    private readonly OutsideClickWatcher _menuOutsideClicks;
    private readonly OutsideClickWatcher _islandOutsideClicks;
    private readonly Action<IslandSettings>? _saveSettings;
    private readonly Func<UpdateInfo?> _availableUpdate;
    private System.Windows.Interop.HwndSource? _hwndSource;

    // Pointer over the island and an open context menu both hold temporary states; the last value sent is kept.
    private bool _pointerInside;
    private bool _menuOpen;
    private bool _dragActive;
    private bool _interactionSent;

    // Hold-and-drag: a press that stays within HoldSlop pixels for HoldDuration turns into a drag of the island.
    private static readonly TimeSpan HoldDuration = TimeSpan.FromMilliseconds(350);
    private const double HoldSlop = 4.0;
    private readonly System.Windows.Threading.DispatcherTimer _holdTimer;
    private bool _holdPending;
    private bool _dragging;
    private bool _dragMoved;
    private bool _suppressClick;
    // The island cannot be closed by the user or by another app's WM_CLOSE: only internal shutdown paths set this.
    private bool _allowClose;
    private double _pressX;
    private double _pressY;
    // Pointer offset from the island's top-centre when the drag began (physical pixels).
    private double _grabX;
    private double _grabY;
    // Last physical top-centre of the island during a drag; saved on release. Docked, X is the pointer and Y the centre.
    private int _dragX;
    private int _dragY;

    // Surface refresh after sleep/unlock/display change (see ScheduleSurfaceRefresh).
    private static readonly TimeSpan[] SurfaceRefreshDelays = { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(6) };
    private readonly System.Windows.Threading.DispatcherTimer _surfaceTimer;
    private int _surfaceRefreshStep;

    // Throw to Mini: recent pointer samples of a drag (physical px, Environment.TickCount64 ms). A fast rise on release minimises.
    private const long ThrowBufferMs = 150;
    private const long ThrowWindowMs = 120;
    private const long ThrowMinSpanMs = 30;
    private const double ThrowSpeedDip = 1000.0;
    private readonly List<(long Time, double X, double Y)> _dragSamples = new();
    private IReadOnlyList<MonitorInfo>? _dragMonitors;

    // Edge the island is docked to. The only source for alignment, layer, shape and placement.
    private DockEdge _dock = DockEdge.None;

    public IslandWindow(IslandViewModel vm, MonitorService monitors, Func<IslandSettings> settings,
        Action<IslandSettings>? saveSettings = null, Func<UpdateInfo?>? availableUpdate = null)
    {
        InitializeComponent();
        AttachFileDrop();

        _vm = vm;
        _monitors = monitors;
        _settings = settings;
        _saveSettings = saveSettings;
        _availableUpdate = availableUpdate ?? (() => null);
        DataContext = vm;

        IslandSettings initial = settings();
        _transitions = new IslandTransitions(
            IslandShape,
            RootGrid,
            new System.Windows.UIElement[]
            {
                CompactLayer, VolumeLayer, VerticalCompactLayer, VerticalVolumeLayer,
                PreviewLayer, NoticeLayer, ShelfLayer, ClipboardLayer, MiniLayer,
            },
            MotionPreferences.EffectiveReduceMotion(initial.ReduceAnimations),
            new System.Windows.UIElement[] { ShelfLayer, ClipboardLayer });

        PreviewLayer.Attach(vm);
        NoticeLayer.Attach(vm);
        ShelfLayer.Attach(vm);
        ClipboardLayer.Attach(vm);
        ShelfLayer.LayoutChanged += OnShelfLayoutChanged;
        ShelfLayer.DragActiveChanged += OnShelfDragActiveChanged;

        _menu = new IslandContextMenu();
        _menu.Bind(vm);
        _menu.SettingsRequested += () => OpenSettingsRequested?.Invoke();
        _menu.TasksRequested += () => OpenTasksRequested?.Invoke();
        _menu.OpenMentalSiteRequested += () => OpenMentalSiteRequested?.Invoke();
        _menu.StopMentalSiteRequested += () => StopMentalSiteRequested?.Invoke();
        _menu.ResetPositionRequested += OnResetPositionRequested;
        _menu.InstallUpdateRequested += () => InstallUpdateRequested?.Invoke();
        _menu.CheckUpdateRequested += () => CheckUpdateRequested?.Invoke();
        _menu.Opened += (_, _) => SetMenuOpen(true);
        _menu.Closed += (_, _) => SetMenuOpen(false);
        // The overlay never activates, so WPF cannot dismiss the menu on a click elsewhere; watch for those clicks.
        _menuOutsideClicks = new OutsideClickWatcher(Dispatcher, (x, y) => Contains(MenuScreenBounds(), x, y), () => _menu.IsOpen = false);
        // The shelf and the Clipboard close only on a press outside the island. A press on the open menu is not outside.
        _islandOutsideClicks = new OutsideClickWatcher(Dispatcher,
            (x, y) => Contains(IslandScreenBounds(), x, y) || (_menuOpen && Contains(MenuScreenBounds(), x, y)),
            OnOutsideIslandClick);

        // The saved dock is aligned first, so the first mode is shown already in its docked form.
        ApplyDock(EffectiveDock(initial));
        ApplyMode(vm.Mode, instant: true);
        if (vm.Suspended) _transitions.SnapRootOpacity(0.0);
        RootGrid.IsHitTestVisible = !vm.Suspended;

        Reposition(initial);

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            if (!_vm.Suspended) ShelfLayer.SchedulePrewarm();
        };
        DpiChanged += (_, _) =>
        {
            _dragMonitors = null;
            Reposition();
        };
        Closed += OnClosed;
        // The overlay never activates, so this is only a fallback that dismisses the menu if activation moves away.
        Deactivated += (_, _) => _menu.IsOpen = false;

        IslandShape.MouseEnter += (_, _) =>
        {
            _pointerInside = true;
            UpdateInteraction(_vm.Mode);
        };
        IslandShape.MouseLeave += (_, _) =>
        {
            _pointerInside = false;
            UpdateInteraction(_vm.Mode);
        };

        _holdTimer = new System.Windows.Threading.DispatcherTimer { Interval = HoldDuration };
        _holdTimer.Tick += OnHoldElapsed;

        _surfaceTimer = new System.Windows.Threading.DispatcherTimer { Interval = SurfaceRefreshDelays[0] };
        _surfaceTimer.Tick += OnSurfaceRefreshTick;

        IslandShape.MouseWheel += OnIslandWheel;
        IslandShape.MouseLeftButtonDown += OnIslandPressed;
        IslandShape.MouseMove += OnIslandMouseMove;
        IslandShape.MouseLeave += (_, _) => CheckHoldSlop();
        // The release handler runs first so a drag can swallow the click that ends it.
        IslandShape.MouseLeftButtonUp += OnIslandReleased;
        IslandShape.MouseLeftButtonUp += OnIslandClicked;
        IslandShape.MouseRightButtonUp += OnIslandRightClicked;
        IslandShape.LostMouseCapture += OnIslandCaptureLost;

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Idle.PropertyChanged += OnIdlePropertyChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    /// <summary>"Open Settings" was chosen from the island context menu.</summary>
    public event Action? OpenSettingsRequested;

    /// <summary>Arquivos soltos na ilha devem ser enviados para o outro PC (setor "Enviar para outro PC" do orbit).</summary>
    public event Action<IReadOnlyList<string>>? SendToPeerRequested;

    /// <summary>"Tarefas do foco" was chosen from the island context menu.</summary>
    public event Action? OpenTasksRequested;

    /// <summary>"Abrir Rotina Blindada (HTTPS)" was chosen from the island context menu.</summary>
    public event Action? OpenMentalSiteRequested;

    /// <summary>"Encerrar site Rotina Blindada" was chosen from the island context menu.</summary>
    public event Action? StopMentalSiteRequested;

    public void SetMentalSiteRunning(bool running) => _menu.SetMentalSiteRunning(running);

    /// <summary>Allows the window to close during an internal shutdown (update, OS logoff/shutdown, exit).</summary>
    internal void AllowCloseForShutdown() => _allowClose = true;

    /// <summary>Closes the window during an internal shutdown; every user-facing close path is refused.</summary>
    internal void CloseForShutdown()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>The window stays alive when something tries to close it (Close(), Alt+F4, WM_CLOSE).</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_allowClose) e.Cancel = true;
    }

    /// <summary>"Install update" was chosen from the island context menu (shown only when an update is known).</summary>
    public event Action? InstallUpdateRequested;

    /// <summary>"Check for updates" was chosen in the context menu.</summary>
    public event Action? CheckUpdateRequested;

    /// <summary>Explorer recreated the taskbar (its "TaskbarCreated" broadcast). Raised on the UI thread after the overlay is re-asserted.</summary>
    public event Action? TaskbarRecreated;

    /// <summary>Re-reads settings (monitor, sizes, top margin, reduced motion, shelf widgets) and applies them.</summary>
    public void ApplySettings()
    {
        IslandSettings settings = _settings();
        _transitions.ReduceAnimations = MotionPreferences.EffectiveReduceMotion(settings.ReduceAnimations);
        _vm.RefreshMotionPreferences();
        ShelfLayer.SetSaved(settings.GetShelfRows());

        SyncDock(settings);
        ApplyShape(_vm.Mode, settings, instant: false);
        Reposition(settings);
    }

    /// <summary>Re-asserts topmost without activating, then repositions. Call on display-settings change.</summary>
    public void Nudge()
    {
        _dragMonitors = null;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) OverlayWindowService.KeepOnTop(hwnd);
        SyncDock(_settings());
        Reposition();
        ScheduleSurfaceRefresh();
    }

    /// <summary>
    /// A layered (AllowsTransparency) WPF window can come back from sleep, unlock or a monitor wake with a blank surface:
    /// the process keeps running and the window stays visible, topmost and in place, but nothing is drawn, and a second
    /// launch exits on the single-instance guard. The graphics stack is often not ready when the notification arrives,
    /// so Nudge alone is too early. Re-show the window twice after the event; the second pass catches a slow wake.
    /// </summary>
    private void ScheduleSurfaceRefresh()
    {
        _surfaceRefreshStep = 0;
        _surfaceTimer.Interval = SurfaceRefreshDelays[0];
        _surfaceTimer.Stop();
        _surfaceTimer.Start();
    }

    private void OnSurfaceRefreshTick(object? sender, EventArgs e)
    {
        _surfaceTimer.Stop();
        RefreshSurface();

        if (++_surfaceRefreshStep >= SurfaceRefreshDelays.Length) return;
        _surfaceTimer.Interval = SurfaceRefreshDelays[_surfaceRefreshStep];
        _surfaceTimer.Start();
    }

    /// <summary>Hides and shows the window in one turn so WPF presents a fresh layered surface. Skips a hidden or dragged island.</summary>
    private void RefreshSurface()
    {
        if (_vm.Suspended || _dragging || Visibility != System.Windows.Visibility.Visible) return;

        Visibility = System.Windows.Visibility.Hidden;
        Visibility = System.Windows.Visibility.Visible;
        RootGrid.InvalidateVisual();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) OverlayWindowService.KeepOnTop(hwnd);
    }

    /// <summary>
    /// The dock in force for these settings: the saved one only while its custom position sits on the chosen
    /// monitor. A position saved on another (or a vanished) monitor is cleared and persisted once, so the
    /// island can never be stranded where the user is not looking; the applier's follow-up pass sees the
    /// cleared settings and does not save again.
    /// </summary>
    private DockEdge EffectiveDock(IslandSettings settings)
    {
        IReadOnlyList<MonitorInfo> monitors = _monitors.GetMonitors();
        if (IslandPlacement.NeedsCustomReset(settings, monitors)
            && IslandPlacement.NeedsCustomReset(_settings(), monitors))
        {
            _saveSettings?.Invoke(IslandPlacement.WithoutCustomPosition(_settings()));
        }
        return IslandPlacement.EffectiveDock(settings, monitors);
    }

    /// <summary>Follows the dock in the settings. A drag owns the dock while it runs; its result is saved on release.</summary>
    private void SyncDock(IslandSettings settings)
    {
        DockEdge dock = EffectiveDock(settings);
        if (!_dragging && dock != _dock) SetDock(dock, instant: false);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        OverlayWindowService.ApplyOverlayStyles(hwnd);

        _hwndSource = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        Reposition();
        if (_vm.Suspended) Visibility = System.Windows.Visibility.Hidden;
    }

    /// <summary>Never activate on click, so the overlay cannot take focus from the foreground app. Also handles an Explorer restart.</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            handled = true;
            return (IntPtr)MaNoActivate;
        }

        // The island is not closable: refuse WM_CLOSE and the window menu's Close command until an internal shutdown.
        if (msg == WmClose || (msg == WmSysCommand && ((long)wParam & 0xFFF0) == ScClose))
        {
            if (!_allowClose)
            {
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg == WmEndSession && wParam != IntPtr.Zero)
        {
            // Windows is really ending the session (logoff/shutdown): let it close, unlike a canceled query.
            _allowClose = true;
        }

        // Explorer restarted: the taskbar and topmost ordering were rebuilt, so re-assert the overlay and let the tray refresh.
        uint taskbarCreated = OverlayWindowService.TaskbarCreatedMessage;
        if (taskbarCreated != 0 && (uint)msg == taskbarCreated)
        {
            Serilog.Log.Information("Explorer restarted (TaskbarCreated): re-asserting the overlay and tray icon");
            Nudge();
            TaskbarRecreated?.Invoke();
        }
        return IntPtr.Zero;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IslandViewModel.Mode):
                ApplyMode(_vm.Mode, instant: !IsVisible);
                break;
            case nameof(IslandViewModel.Suspended):
                ApplySuspended(_vm.Suspended);
                break;
            case nameof(IslandViewModel.PomodoroRunning):
            case nameof(IslandViewModel.MentalTwitterRunning):
                // The compact capsule widens while a pomodoro or Twitter timer runs.
                if (_vm.Mode == IslandMode.Compact) ApplyShape(IslandMode.Compact, _settings(), instant: false);
                break;
            case nameof(IslandViewModel.HasPendingTasks):
                // Reserve room for the task indicator in either compact orientation.
                if (_vm.Mode == IslandMode.Compact) ApplyShape(IslandMode.Compact, _settings(), instant: false);
                break;
            case nameof(IslandViewModel.Notice):
                // Notice is bound through a snapshot: update it during the same layer transition, after the old
                // toast has faded out. This keeps back-to-back notices visually legible.
                if (_vm.Mode == IslandMode.Notice)
                    _transitions.ShowLayer(NoticeLayer, instant: false, beforeIn: () => NoticeLayer.SetNotice(_vm.Notice));
                break;
        }
    }

    /// <summary>The idle content appears or goes: the Compact capsule widens or narrows (a spring; the content is not swapped).</summary>
    private void OnIdlePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IdlePresenter.HasContent) && _vm.Mode == IslandMode.Compact)
        {
            ApplyShape(IslandMode.Compact, _settings(), instant: false);
        }
    }

    private void ApplyMode(IslandMode mode, bool instant)
    {
        // Entering edit mode starts from the saved rows; the shape must already see the working copy.
        if (mode == IslandMode.Customize) ShelfLayer.BeginEdit(_settings().GetShelfRows());

        ShowMode(mode, instant);
    }

    /// <summary>Shows a mode's shape and layer in the current dock. Leaves the shelf's working copy alone.</summary>
    private void ShowMode(IslandMode mode, bool instant)
    {
        ApplyShape(mode, _settings(), instant);

        System.Windows.UIElement layer = LayerFor(mode);
        Action? beforeIn = ReferenceEquals(layer, ShelfLayer)
            ? ShelfPresentation(mode == IslandMode.Customize)
            : ReferenceEquals(layer, NoticeLayer)
                ? () => NoticeLayer.SetNotice(_vm.Notice)
                : null;
        _transitions.ShowLayer(layer, instant, beforeIn);

        UpdateOutsideClickWatch(mode);
        UpdateInteraction(mode);
    }

    /// <summary>Stores the dock and aligns the island to it: flush to the edge and centred vertically when docked.</summary>
    private void ApplyDock(DockEdge dock)
    {
        _dock = dock;
        IslandShape.HorizontalAlignment = dock switch
        {
            DockEdge.Left => System.Windows.HorizontalAlignment.Left,
            DockEdge.Right => System.Windows.HorizontalAlignment.Right,
            _ => System.Windows.HorizontalAlignment.Center,
        };
        IslandShape.VerticalAlignment = dock == DockEdge.None
            ? System.Windows.VerticalAlignment.Top
            : System.Windows.VerticalAlignment.Center;
    }

    /// <summary>Docks the island to an edge (or None) and shows the current mode in that form.</summary>
    private void SetDock(DockEdge dock, bool instant)
    {
        ApplyDock(dock);
        ShowMode(_vm.Mode, instant);
    }

    /// <summary>Switches the shared shelf between the saved presentation and edit presentation.</summary>
    private Action ShelfPresentation(bool editing) =>
        () => ShelfLayer.SetPresentation(editing, _settings().GetShelfRows());

    /// <summary>The island is as wide as the row on screen (the working copy's row in edit mode).</summary>
    private void ApplyShape(IslandMode mode, IslandSettings settings, bool instant)
    {
        IEnumerable<string> shelfIds = ShelfLayer.PageIds(editing: mode == IslandMode.Customize);
        ShapeSize shape = IslandShapeTable.For(mode, settings, _vm.PomodoroRunning, _vm.HasPendingTasks,
            shelfIds, vertical: _dock != DockEdge.None, idleShown: _vm.Idle.HasContent,
            mentalRunning: _vm.MentalTwitterRunning);
        // Pin the shelf's layout size to the target once per shape change, so widgets are not re-measured every spring frame.
        if (mode is IslandMode.Expanded or IslandMode.Customize)
        {
            if (ShelfLayer.Width != shape.Width) ShelfLayer.Width = shape.Width;
            if (ShelfLayer.Height != shape.Height) ShelfLayer.Height = shape.Height;
        }
        _transitions.SetShape(shape.Width, shape.Height, shape.Radius, instant);
    }

    /// <summary>A card or tile drag is in progress: keep the island open even if the pointer leaves it.</summary>
    private void OnShelfDragActiveChanged(bool active)
    {
        _dragActive = active;
        UpdateInteraction(_vm.Mode);
    }

    /// <summary>The shelf's row on screen or its rows changed (edit, drag preview, row change): resize the shape (a spring, no content swap).</summary>
    private void OnShelfLayoutChanged()
    {
        if (_vm.Mode is IslandMode.Expanded or IslandMode.Customize) ApplyShape(_vm.Mode, _settings(), instant: false);
    }

    private void ApplySuspended(bool suspended)
    {
        if (suspended)
        {
            RootGrid.IsHitTestVisible = false;
            _transitions.FadeRoot(0.0, () =>
            {
                // Only hide if we are still suspended when the fade completes.
                if (_vm.Suspended) Visibility = System.Windows.Visibility.Hidden;
            });
            return;
        }

        RootGrid.IsHitTestVisible = true;
        if (Visibility != System.Windows.Visibility.Visible) Visibility = System.Windows.Visibility.Visible;
        // Coming back from suspension, re-assert topmost: another window may have taken the top slot meanwhile.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) OverlayWindowService.KeepOnTop(hwnd);
        _transitions.FadeRoot(1.0, null);
    }

    /// <summary>Windows animation switch changed: refresh the effective reduced-motion state without waiting for settings.</summary>
    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!MotionPreferences.IsMotionParameter(e.PropertyName)) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplyMotionPreference));
            return;
        }
        ApplyMotionPreference();
    }

    private void ApplyMotionPreference() =>
        _transitions.ReduceAnimations = MotionPreferences.EffectiveReduceMotion(_settings().ReduceAnimations);

    /// <summary>Wheel accumulator and cooldown for responsive page turns (discrete notches and smooth trackpads).</summary>
    private const double WheelTurnThreshold = 100.0;
    private const double WheelMinIntervalMs = 110.0;
    private const double WheelGestureResetMs = 300.0;
    private long _lastWheelTicks;
    private long _lastWheelPageTicks;
    private double _wheelAccum;

    /// <summary>
    /// Mouse wheel over the island turns its pages: the shelf rows top to bottom, then the Clipboard. Down is the next
    /// page, up the previous one, with no wrap. From any temporary state it reopens the last panel. Accumulates delta
    /// so touchpads feel natural and notches reverse immediately without a rigid 400 ms lockout.
    /// </summary>
    private void OnIslandWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm.Suspended || e.Delta == 0) return;

        long nowTicks = Environment.TickCount64;
        // Reset accumulator after a short pause or when reversing scroll direction.
        if (nowTicks - _lastWheelTicks > WheelGestureResetMs
            || (_wheelAccum != 0.0 && Math.Sign(e.Delta) != Math.Sign(_wheelAccum)))
        {
            _wheelAccum = 0.0;
        }
        _lastWheelTicks = nowTicks;

        bool directionReversal = Math.Sign(e.Delta) != Math.Sign(_lastWheelDirection);
        if (!directionReversal && nowTicks - _lastWheelPageTicks < WheelMinIntervalMs)
        {
            e.Handled = true;
            return;
        }

        _wheelAccum += e.Delta;
        if (Math.Abs(_wheelAccum) < WheelTurnThreshold)
        {
            e.Handled = true;
            return;
        }

        bool down = _wheelAccum < 0;
        _wheelAccum = 0.0;
        switch (_vm.Mode)
        {
            case IslandMode.Compact or IslandMode.Volume or IslandMode.MediaPreview or IslandMode.Notice:
                _vm.ReopenCommand.Execute(null);
                break;
            case IslandMode.Expanded or IslandMode.Customize when ShelfLayer.TryMovePage(down ? 1 : -1):
                break;
            case IslandMode.Expanded when down && _settings().ClipboardEnabled
                                           && ShelfLayer.Page == ShelfLayer.PageCount(editing: false) - 1:
                _vm.OpenClipboardCommand.Execute(null);
                break;
            case IslandMode.Clipboard when !down:
                // Up from the Clipboard lands on the last shelf row; cross-fade handles the entry smoothly.
                ShelfLayer.JumpToPage(ShelfLayer.PageCount(editing: false) - 1);
                _vm.ExpandCommand.Execute(null);
                break;
            default:
                return;
        }

        _lastWheelPageTicks = nowTicks;
        _lastWheelDirection = down ? -1 : 1;
        e.Handled = true;
    }

    private int _lastWheelDirection;

    private void OnIslandClicked(object sender, MouseButtonEventArgs e)
    {
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }

        // A click on the Mini pill restores Compact; a further click on Compact expands as usual.
        if (_vm.Mode == IslandMode.Mini)
        {
            _vm.CollapseCommand.Execute(null);
            return;
        }

        bool canExpand = _vm.Mode is IslandMode.Compact or IslandMode.Volume
            or IslandMode.MediaPreview or IslandMode.Notice;
        if (canExpand && _vm.ReopenCommand.CanExecute(null))
        {
            _vm.ReopenCommand.Execute(null);
        }
    }

    private void OnIslandRightClicked(object sender, MouseButtonEventArgs e)
    {
        if (_vm.Suspended) return;

        _menu.SetClipboardAvailable(_settings().ClipboardEnabled);
        _menu.SetResetAvailable(_settings().UseCustomPosition);
        _menu.SetMinimizeAvailable(_vm.Mode != IslandMode.Mini);
        _menu.SetUpdateAvailable(_availableUpdate()?.Tag);
        _menu.PlacementTarget = IslandShape;
        _menu.Placement = PlacementMode.MousePoint;
        _menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>Screen rectangle (physical pixels) of the open context menu's popup window.</summary>
    private (int Left, int Top, int Right, int Bottom)? MenuScreenBounds()
    {
        if (PresentationSource.FromVisual(_menu) is not HwndSource source) return null;
        return Island.Windows.Display.WindowAppearance.ScreenBounds(source.Handle);
    }

    /// <summary>Screen rectangle (physical pixels) of the island shape. A press inside it never closes the island.</summary>
    private (int Left, int Top, int Right, int Bottom)? IslandScreenBounds()
    {
        if (!IslandShape.IsLoaded) return null;
        System.Windows.Point topLeft = IslandShape.PointToScreen(new System.Windows.Point(0.0, 0.0));
        System.Windows.Point bottomRight = IslandShape.PointToScreen(new System.Windows.Point(IslandShape.ActualWidth, IslandShape.ActualHeight));
        return ((int)Math.Floor(topLeft.X), (int)Math.Floor(topLeft.Y), (int)Math.Ceiling(bottomRight.X), (int)Math.Ceiling(bottomRight.Y));
    }

    private static bool Contains((int Left, int Top, int Right, int Bottom)? bounds, int x, int y) =>
        bounds is { } b && x >= b.Left && x < b.Right && y >= b.Top && y < b.Bottom;

    private void SetMenuOpen(bool open)
    {
        _menuOpen = open;
        if (open) _menuOutsideClicks.Start();
        else _menuOutsideClicks.Stop();
        UpdateInteraction(_vm.Mode);
    }

    /// <summary>The shelf and the Clipboard watch for presses outside the island; no other mode closes on a press.</summary>
    private void UpdateOutsideClickWatch(IslandMode mode)
    {
        if (mode is IslandMode.Expanded or IslandMode.Clipboard) _islandOutsideClicks.Start();
        else _islandOutsideClicks.Stop();
    }

    /// <summary>A press outside the island closes the shelf or the Clipboard.</summary>
    private void OnOutsideIslandClick()
    {
        if (_vm.Mode is IslandMode.Expanded or IslandMode.Clipboard && _vm.CollapseCommand.CanExecute(null))
        {
            _vm.CollapseCommand.Execute(null);
        }
    }

    /// <summary>Holds temporary states open while the pointer is over a shelf-like mode or a menu is open.</summary>
    private void UpdateInteraction(IslandMode mode)
    {
        bool hold = _menuOpen || _dragActive || (_pointerInside && HoldsInteraction(mode));
        if (hold == _interactionSent) return;

        _interactionSent = hold;
        _vm.SetInteracting(hold);
    }

    private static bool HoldsInteraction(IslandMode mode) =>
        mode is IslandMode.Expanded or IslandMode.Customize or IslandMode.Clipboard;

    /// <summary>Places the window at the saved position, or top-centre on the chosen monitor (physical pixels converted to DIPs).</summary>
    private void Reposition() => Reposition(_settings());

    private void Reposition(IslandSettings settings)
    {
        // A drag moves the window itself; a DPI change during it must not snap the window back to the saved spot.
        if (_dragging) return;

        IReadOnlyList<MonitorInfo> monitors = _monitors.GetMonitors();
        DockEdge dock = EffectiveDock(settings);
        if (IslandPlacement.CustomPositionUsable(settings, monitors)
            && IslandPlacement.MonitorAt(monitors, settings.PositionX, settings.PositionY) is { } saved)
        {
            // Usable means the saved point sits on the chosen monitor. Docked: PositionY is the island's
            // centre and PositionX only picks the monitor.
            if (dock == DockEdge.None)
            {
                var placed = IslandPlacement.PlaceAtPoint(
                    settings.PositionX, settings.PositionY, saved, Width,
                    Math.Max(IslandShape.ActualWidth, settings.CompactWidth), settings.CompactHeight);
                Left = placed.LeftDip;
                Top = placed.TopDip;
            }
            else
            {
                var placed = IslandPlacement.PlaceDocked(settings.PositionY, saved, dock, Width, Height);
                Left = placed.LeftDip;
                Top = placed.TopDip;
            }
            return;
        }

        MonitorResolution resolution = IslandPlacement.ResolveMonitor(monitors, settings);
        if (resolution.FellBackToPrimary)
            Serilog.Log.Warning("Saved monitor {DevicePath} is not attached; using the primary monitor", settings.MonitorDevicePath);
        MonitorInfo monitor = resolution.Monitor;
        (Left, Top) = IslandPlacement.TopCenter(monitor, Width, settings.TopMargin);
    }

    /// <summary>Pointer position in physical screen pixels, the same space as the saved position.</summary>
    private (double X, double Y) CursorScreen()
    {
        System.Windows.Point p = PointToScreen(Mouse.GetPosition(this));
        return (p.X, p.Y);
    }

    /// <summary>Only states without interactive content can be dragged; Expanded, Customize and Clipboard hold controls.</summary>
    private static bool CanDrag(IslandMode mode) =>
        mode is IslandMode.Compact or IslandMode.Volume or IslandMode.MediaPreview or IslandMode.Notice or IslandMode.Mini;

    /// <summary>A press on the island starts the hold timer. Pressing again clears a click swallowed by an earlier drag.</summary>
    private void OnIslandPressed(object sender, MouseButtonEventArgs e)
    {
        _suppressClick = false;
        if (_vm.Suspended || !CanDrag(_vm.Mode)) return;

        (_pressX, _pressY) = CursorScreen();
        _holdPending = true;
        _holdTimer.Start();
    }

    private void OnIslandMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_holdPending)
        {
            CheckHoldSlop();
            return;
        }
        if (!_dragging) return;

        (double cursorX, double cursorY) = CursorScreen();
        RecordDragSample(cursorX, cursorY);
        IReadOnlyList<MonitorInfo> monitors = DragMonitors();
        MonitorInfo pointerMonitor = IslandPlacement.NearestMonitor(monitors, (int)Math.Round(cursorX), (int)Math.Round(cursorY))
            ?? IslandPlacement.ChosenMonitor(monitors, 0);
        double scale = IslandPlacement.ScaleOf(pointerMonitor);

        DockEdge dock = IslandPlacement.DetectDock(cursorX, cursorY, pointerMonitor, _dock);
        if (dock != _dock)
        {
            // Docking or undocking moves the island's centre to the pointer, so it does not jump away from it.
            _grabX = 0.0;
            _grabY = IslandShapeTable.For(_vm.Mode, _settings(), _vm.PomodoroRunning, _vm.HasPendingTasks, Array.Empty<string>(),
                vertical: dock != DockEdge.None, mentalRunning: _vm.MentalTwitterRunning).Height / 2.0 * scale;
            SetDock(dock, instant: false);
        }

        if (_dock != DockEdge.None)
        {
            // Docked: the window stays on its edge and only the centre follows the pointer's Y.
            _dragX = (int)Math.Round(IslandPlacement.ClampRange(cursorX, pointerMonitor.X, pointerMonitor.X + pointerMonitor.Width - 1.0));
            var docked = IslandPlacement.PlaceDocked((int)Math.Round(cursorY), pointerMonitor, _dock, Width, Height);
            Left = docked.LeftDip;
            Top = docked.TopDip;
            _dragY = docked.CentreY;
        }
        else
        {
            // Keep the pointer at the same spot on the island: the top-centre follows the pointer minus the grab offset.
            int x = (int)Math.Round(cursorX - _grabX);
            int y = (int)Math.Round(cursorY - _grabY);
            MonitorInfo monitor = IslandPlacement.NearestMonitor(monitors, x, y) ?? IslandPlacement.ChosenMonitor(monitors, 0);
            var placed = IslandPlacement.PlaceAtPoint(x, y, monitor, Width,
                Math.Max(IslandShape.ActualWidth, _settings().CompactWidth), _settings().CompactHeight);
            Left = placed.LeftDip;
            Top = placed.TopDip;
            (_dragX, _dragY) = (placed.CentreX, placed.TopY);
        }
        _dragMoved = true;
    }

    /// <summary>Cancels a pending hold once the pointer has moved more than HoldSlop from the press point.</summary>
    private void CheckHoldSlop()
    {
        if (!_holdPending) return;

        (double x, double y) = CursorScreen();
        double dx = x - _pressX;
        double dy = y - _pressY;
        if (Math.Sqrt(dx * dx + dy * dy) > HoldSlop) CancelHold();
    }

    private void CancelHold()
    {
        _holdPending = false;
        _holdTimer.Stop();
    }

    /// <summary>The press was held still long enough: the island now follows the pointer.</summary>
    private void OnHoldElapsed(object? sender, EventArgs e)
    {
        _holdTimer.Stop();
        CheckHoldSlop();
        if (!_holdPending) return;

        // The button must still be down, the mode must still allow dragging, and the press must not have been cancelled.
        if (_vm.Suspended || !CanDrag(_vm.Mode) || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            CancelHold();
            return;
        }

        _holdPending = false;
        BeginDrag();
    }

    private IReadOnlyList<MonitorInfo> DragMonitors() => _dragMonitors ??= _monitors.GetMonitors();

    private void BeginDrag()
    {
        _dragging = true;
        _dragMoved = false;
        _dragMonitors = null;

        // The island's top-centre in physical pixels: the pointer keeps its offset from it for the whole drag.
        System.Windows.Point top = IslandShape.PointToScreen(new System.Windows.Point(IslandShape.ActualWidth / 2.0, 0.0));
        (double cursorX, double cursorY) = CursorScreen();
        _grabX = cursorX - top.X;
        _grabY = cursorY - top.Y;
        _dragX = (int)Math.Round(top.X);
        _dragY = (int)Math.Round(top.Y);

        _dragSamples.Clear();
        RecordDragSample(cursorX, cursorY);

        IslandShape.CaptureMouse();
        IslandShape.Opacity = 0.85;
        SetDragHeld(true);
    }

    /// <summary>A drag holds the island in its state like a shelf drag does, so it does not change mode under the pointer.</summary>
    private void SetDragHeld(bool held)
    {
        _dragActive = held;
        UpdateInteraction(_vm.Mode);
    }

    /// <summary>Ends a hold or drag. A drag that moved saves its position; the click that ends a drag is swallowed.</summary>
    private void OnIslandReleased(object sender, MouseButtonEventArgs e)
    {
        CancelHold();
        if (!_dragging) return;

        _dragging = false;
        IslandShape.ReleaseMouseCapture();
        IslandShape.Opacity = 1.0;
        SetDragHeld(false);
        _suppressClick = true;

        if (_dragMoved)
        {
            IReadOnlyList<MonitorInfo> releaseMonitors = DragMonitors();
            SaveDragPosition(releaseMonitors);

            // A throw upward minimises the island, after its position is saved. Already Mini: nothing to do.
            (double releaseX, double releaseY) = CursorScreen();
            RecordDragSample(releaseX, releaseY);
            MonitorInfo releaseMonitor = IslandPlacement.NearestMonitor(releaseMonitors, (int)Math.Round(releaseX), (int)Math.Round(releaseY))
                ?? IslandPlacement.ChosenMonitor(releaseMonitors, 0);
            double releaseScale = IslandPlacement.ScaleOf(releaseMonitor);
            if (_vm.Mode != IslandMode.Mini && IsThrowUp(releaseScale))
            {
                _vm.MinimizeCommand.Execute(null);
            }
        }
        _dragMoved = false;
        _dragSamples.Clear();
        _dragMonitors = null;
    }

    /// <summary>
    /// The capture was taken away mid-drag (Alt+Tab, the Win key, a popup), so the release never reaches the island.
    /// The drag ends where the island is, without a throw. Our own release in <see cref="OnIslandReleased"/> clears
    /// <see cref="_dragging"/> first, so it does not come through here.
    /// </summary>
    private void OnIslandCaptureLost(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;

        _dragging = false;
        IslandShape.Opacity = 1.0;
        SetDragHeld(false);
        // A button still down may be released over the island; that release must not count as a click.
        _suppressClick = Mouse.LeftButton == MouseButtonState.Pressed;

        if (_dragMoved) SaveDragPosition(DragMonitors());
        _dragMoved = false;
        _dragSamples.Clear();
        _dragMonitors = null;
    }

    /// <summary>
    /// Saves the drop point — unless it landed off the chosen monitor. The island lives on the chosen monitor,
    /// so a drop anywhere else clears the custom spot instead of stranding the island there unseen.
    /// </summary>
    private void SaveDragPosition(IReadOnlyList<MonitorInfo> monitors)
    {
        IslandSettings settings = _settings();
        MonitorInfo chosen = IslandPlacement.ChosenMonitor(monitors, settings);
        if (IslandPlacement.MonitorAt(monitors, _dragX, _dragY) is { } at && at.Equals(chosen))
        {
            _saveSettings?.Invoke(settings with
            {
                UseCustomPosition = true,
                Dock = _dock,
                PositionX = _dragX,
                PositionY = _dragY,
            });
        }
        else
        {
            _saveSettings?.Invoke(IslandPlacement.WithoutCustomPosition(settings));
        }
    }

    /// <summary>Keeps the last <see cref="ThrowBufferMs"/> of a drag's pointer positions.</summary>
    private void RecordDragSample(double cursorX, double cursorY)
    {
        long now = Environment.TickCount64;
        _dragSamples.RemoveAll(s => now - s.Time > ThrowBufferMs);
        _dragSamples.Add((now, cursorX, cursorY));
    }

    /// <summary>
    /// True when the pointer rose fast over the last <see cref="ThrowWindowMs"/>: at least <see cref="ThrowSpeedDip"/> DIP/s
    /// upward and more vertical than horizontal. Needs samples spanning at least <see cref="ThrowMinSpanMs"/>.
    /// </summary>
    private bool IsThrowUp(double scale)
    {
        long now = Environment.TickCount64;
        var recent = _dragSamples.Where(s => now - s.Time <= ThrowWindowMs).ToList();
        if (recent.Count < 2) return false;

        (long t0, double x0, double y0) = recent[0];
        (long t1, double x1, double y1) = recent[^1];
        long spanMs = t1 - t0;
        if (spanMs < ThrowMinSpanMs) return false;

        // Samples are physical pixels per second; the threshold scales with the monitor's DPI. Negative vy is upward.
        double seconds = spanMs / 1000.0;
        double vx = (x1 - x0) / seconds;
        double vy = (y1 - y0) / seconds;
        return vy <= -ThrowSpeedDip * scale && Math.Abs(vy) >= 2.0 * Math.Abs(vx);
    }

    /// <summary>"Reset position" was chosen: the island returns to the top-centre of the chosen monitor.</summary>
    private void OnResetPositionRequested() =>
        _saveSettings?.Invoke(IslandPlacement.WithoutCustomPosition(_settings()));

    private System.Windows.UIElement LayerFor(IslandMode mode)
    {
        // A docked island shows its vertical capsule and volume bar.
        bool vertical = _dock != DockEdge.None;
        return mode switch
        {
            IslandMode.Volume => vertical ? VerticalVolumeLayer : VolumeLayer,
            IslandMode.MediaPreview => PreviewLayer,
            IslandMode.Notice => NoticeLayer,
            IslandMode.Expanded => ShelfLayer,
            IslandMode.Customize => ShelfLayer,
            IslandMode.Clipboard => ClipboardLayer,
            // The Mini pill has one form, docked or not.
            IslandMode.Mini => MiniLayer,
            _ => vertical ? VerticalCompactLayer : CompactLayer,
        };
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Idle.PropertyChanged -= OnIdlePropertyChanged;
        ShelfLayer.LayoutChanged -= OnShelfLayoutChanged;
        ShelfLayer.DragActiveChanged -= OnShelfDragActiveChanged;
        _menu.IsOpen = false;
        _menuOutsideClicks.Dispose();
        _islandOutsideClicks.Dispose();
        CancelHold();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }
}
