using System.Diagnostics;
using System.Globalization;
using System.IO;
using Island.App.Audio;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Island.App.Composition;
using Island.App.Diagnostics;
using Island.App.Shell;
using Island.App.ViewModels;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Clipboard;
using Island.Core.Capture;
using Island.Core.Pomodoro;
using Island.Core.Progress;
using Island.Core.Tasks;
using Island.Windows.Focus;
using Island.Windows.Input;
using Island.Windows.Pomodoro;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.GameNotes;
using Island.Core.Models;
using Island.Core.Notes;
using Island.Core.Performance;
using Island.Windows.Configuration;
using Island.Windows.Display;
using Island.Windows.Guardian;
using Island.Windows.Phone;
using Island.Windows.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Serilog;
using MessageBox = System.Windows.MessageBox;

namespace Island.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceGuard? _guard;
    private ServiceProvider? _services;
    private IslandWindow? _window;
    private ClipboardCaptureQueue? _clipboardCaptureQueue;
    private EventHandler<ClipboardItem>? _clipboardItemCaptured;
    private PomodoroTransitionWindow? _pomodoroTransitionWindow;
    private SettingsWindow? _settingsWindow;
    private TrayIconService? _tray;
    private SysGuardHost? _sysGuard;
    private DispatcherTimer? _demoTimer;
    private GlobalHotkey? _hotkey;
    private QuickNotesHotkeyController? _quickNotesHotkey;
    private QuickNotesWindowManager? _quickNotesWindowManager;
    private bool _quitRequestInProgress;
    private AngryPomodoro? _angry;
    private SoakRunner? _soak;
    private ISystemNoticeSource[] _systemNoticeSources = [];
    private IslandCoordinator? _noticeCoordinator;
    private AngryLiveStateWriter? _liveState;
    private PomodoroContinuity? _pomodoroContinuity;
    private PhoneBlockFlow? _phoneBlock;
    private SettingsTamperWatch? _settingsTamperWatch;

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (ClipboardReader.RunIfRequested(e.Args) is { } clipboardExitCode)
        {
            Environment.Exit(clipboardExitCode);
            return;
        }

        RegisterExitTrace(e.Args);

        // --guardian <pidPai> <estado>: hidden companion process that reopens the island and keeps the browser title
        // guard when the island is killed during Angry. Handled before any UI, logging or dependency injection, so it
        // never creates a window and never takes the single-instance mutex (the island it watches owns that one).
        if (GuardianHost.IsGuardianInvocation(e.Args))
        {
            Environment.Exit(GuardianHost.Run(e.Args));
            return;
        }

        // Fusão com o SysGuard: os modos de serviço/Connect/setup rodam no mesmo exe, sem janela da ilha.
        if (SysGuard.SysGuardEntry.HasMode(e.Args))
        {
            Environment.Exit(SysGuard.SysGuardEntry.Run(e.Args));
            return;
        }

        base.OnStartup(e);

        // A failure anywhere in startup ends the app with a message. Without this, an exception after the first await
        // reached DispatcherUnhandledException (which marks it handled) and left a process with no tray or hotkeys.
        try
        {
            await StartAsync(e);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            if (!e.Args.Contains("--smoke-test"))
            {
                MessageBox.Show("O Dynamic Island não conseguiu iniciar. Os detalhes estão em %LocalAppData%\\DynamicIsland\\logs.",
                    "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(1);
        }
    }

    // Saídas normais passam pelo ProcessExit. Falhas nativas e encerramentos forçados podem sair
    // sem registrar uma linha; o código de saída e o dump identificam a falha.
    private static readonly object ExitTraceGate = new();
    private static bool _exitTraceRegistered;

    private void RegisterExitTrace(string[] args)
    {
        lock (ExitTraceGate)
        {
            if (_exitTraceRegistered) return;
            _exitTraceRegistered = true;
        }

        string argText = string.Join(' ', args);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => WriteExitTrace("ProcessExit", argText);
        SessionEnding += (_, _) => WriteExitTrace("SessionEnding", argText);
    }

    private static void WriteExitTrace(string kind, string args)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "logs");
            Directory.CreateDirectory(dir);
            string line = $"{DateTimeOffset.Now:o} pid={Environment.ProcessId} {kind} args=[{args}]{Environment.NewLine}";
            lock (ExitTraceGate) File.AppendAllText(Path.Combine(dir, "exit-trace.log"), line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                        or System.Security.SecurityException)
        {
            // Rastreio é melhor-esforço: nunca pode derrubar a saída do processo.
        }
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        // --smoke-test (used by release.ps1): run the real startup with fake services next to a running instance, then
        // exit 0 after a few seconds, or 1 on the first unhandled exception. Catches an app that does not start before it is published.
        bool smoke = e.Args.Contains("--smoke-test");
        if (!smoke)
        {
            _guard = SingleInstanceGuard.TryAcquire("DynamicIsland");
            if (_guard is null && e.Args.Contains("--elevated-handoff"))
            {
                // Reinício elevado: a instância atual está saindo depois de nos lançar; espera
                // até 15 s pelo mutex dela em vez de desistir como segunda instância comum.
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                while (_guard is null && DateTimeOffset.UtcNow < deadline)
                {
                    Thread.Sleep(100);
                    _guard = SingleInstanceGuard.TryAcquire("DynamicIsland");
                }
            }

            if (_guard is null)
            {
                WriteExitTrace("SingleInstanceGuard: outra instância já roda; encerrando ESTA instância", string.Join(' ', e.Args));
                Shutdown();
                return;
            }
        }

        // Software rendering: the island is a small layered window, and the GPU path costs far more than it saves.
        // It loads the display driver (about 60 MB private memory and 1,200 handles here) and reads every frame back
        // from the GPU, which used more CPU than rasterizing the pill directly. Must be set before the first window.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "logs");
        Log.Logger = new LoggerConfiguration()
            .WriteTo.File(Path.Combine(logDir, "island-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 5)
            .CreateLogger();
        Island.App.Diagnostics.SerilogTraceListener.Install(Log.Logger);
        var loggerFactory = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
        if (e.Args.Contains("--elevated-handoff"))
            Log.Information("Instância elevada assumiu após transferência (Reiniciar como administrador)");

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error(ex.Exception, "Unhandled UI exception");
            ex.Handled = true;
            if (smoke) Shutdown(1);
        };

        TimeSpan? soak = ParseSoak(e.Args);
        bool demo = e.Args.Contains("--demo") || soak is not null || smoke;
        _services = ServiceRegistration.Build(demo, loggerFactory);
        var sp = _services;

        var quickNotes = sp.GetRequiredService<QuickNotesService>();
        try { await quickNotes.InitializeAsync(); }
        catch (Exception ex) { Log.Error(ex, "Quick notes failed to initialize"); }

        // GameNotes: the foreground game is tracked from launch, so its notes are ready when the widget or Ctrl+Alt+G opens them.
        sp.GetRequiredService<IForegroundGameTracker>().Start();
        sp.GetRequiredService<GameNotesHotkeyController>().Start();
        try { await sp.GetRequiredService<GameNotesService>().InitializeAsync(); }
        catch (Exception ex) { Log.Error(ex, "Game notes failed to initialize"); }
        _quickNotesWindowManager = sp.GetRequiredService<QuickNotesWindowManager>();
        _quickNotesHotkey = new QuickNotesHotkeyController(
            () => new GlobalHotkey(GlobalHotkey.ModControl | GlobalHotkey.ModAlt, 0x4E /* N */),
            _quickNotesWindowManager.OpenForCapture,
            action => Dispatcher.BeginInvoke(action),
            conflict =>
            {
                _quickNotesWindowManager.SetHotkeyConflict(conflict);
                if (conflict) Log.Warning("Ctrl+Alt+N is already taken; quick-notes hotkey is unavailable");
            });

        var holder = sp.GetRequiredService<SettingsHolder>();
        var monitors = sp.GetRequiredService<MonitorService>();
        var media = sp.GetRequiredService<IMediaService>();
        var volume = sp.GetRequiredService<IVolumeService>();
        var display = sp.GetRequiredService<IDisplayService>();
        var coordinator = sp.GetRequiredService<IslandCoordinator>();

        var applier = sp.GetRequiredService<SettingsApplier>();
        var vm = sp.GetRequiredService<IslandViewModel>();
        var updates = sp.GetRequiredService<IUpdateService>();
        var angryResume = sp.GetRequiredService<JsonAngryResumeStore>();
        _window = new IslandWindow(vm, monitors, sp.GetRequiredService<Func<IslandSettings>>(), applier.Apply, () => updates.Available);
        applier.Applied = () => Dispatcher.BeginInvoke(() =>
        {
            _window?.ApplySettings();
            _quickNotesHotkey?.SetEnabled(holder.Current.QuickNotesHotkeyEnabled);
        });
        // The change stays applied in memory; tell the user it will not survive a restart until a later save works.
        applier.SaveFailed = _ => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice("Configurações não foram salvas", "A mudança vale até fechar a ilha; tente de novo.", "timer", Urgent: true)));
        _quickNotesHotkey.SetEnabled(holder.Current.QuickNotesHotkeyEnabled);
        _window.OpenSettingsRequested += () => OpenSettings(holder, applier, monitors);
        _window.OpenTasksRequested += () =>
        {
            PomodoroTaskLink tasks = sp.GetRequiredService<PomodoroTaskLink>();
            FocusTasksWindow.ShowFor(tasks.Board, tasks, holder.Current.ReduceAnimations, _window);
        };
        _window.QuitRequested += RequestQuit;
        _window.InstallUpdateRequested += () => _ = InstallUpdateAsync(updates, coordinator, angryResume);
        _window.CheckUpdateRequested += () => _ = CheckUpdatesFromMenuAsync(updates, coordinator);
        _window.TaskbarRecreated += () => _tray?.Refresh();
        // O orbit pede o envio ao outro PC; o handler lê _sysGuard no disparo (criado mais abaixo na inicialização).
        _window.SendToPeerRequested += paths => _sysGuard?.SendPathsToPeer(paths);
        _window.Show();

        volume.Initialize();
        display.Start();
        try { await media.InitializeAsync(); }
        catch (Exception ex) { Log.Error(ex, "Media service failed to initialize"); }
        // The Mini pill is remembered: keep the saved flag in step with the island state (written only when it changes).
        coordinator.SubscriberFailed += ex => Log.Error(ex, "Island state subscriber failed");
        coordinator.StateChanged += state =>
        {
            bool mini = state.Mode == IslandMode.Mini;
            if (mini == holder.Current.Minimized) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (mini != holder.Current.Minimized) applier.Apply(holder.Current with { Minimized = mini });
            });
        };
        coordinator.Start();

        _noticeCoordinator = coordinator;
        _systemNoticeSources = sp.GetServices<ISystemNoticeSource>().ToArray();
        foreach (var source in _systemNoticeSources)
        {
            source.NoticeRaised += OnSystemNoticeRaised;
            try { source.Start(); }
            catch (Exception ex) { Log.Warning(ex, "System notice source failed to start"); }
        }

        // Performance: temperature alerts are normal notices; sampling starts here (alerts on, or the widget on screen).
        PerformanceWiring.Attach(sp.GetRequiredService<PerformanceMonitor>(), coordinator);

        // Progress of the Suite: running tasks show on the capsule and in the Tasks widget; a finished or failed one raises a notice.
        ProgressWiring.Attach(sp.GetRequiredService<ProgressTracker>(), coordinator);

        // Angry pomodoro: browsers on distracting sites are minimized for the whole session; a blocked site raises a notice.
        var angry = sp.GetRequiredService<AngryPomodoro>();
        var siteGuard = sp.GetRequiredService<ForegroundSiteGuard>();
        var focusTimer = sp.GetRequiredService<PomodoroTimer>();
        focusTimer.ListenerFailed += ex => Log.Error(ex, "A Pomodoro timer subscriber failed; the timer keeps running");
        _angry = angry;
        // Twitter/X and Instagram open only in the final minute of a running break; the rest of the break keeps them
        // blocked, and adult content is blocked throughout. The timer is observed too because that minute starts
        // without any change to IsLocked.
        SiteGuardMode GuardSiteMode() => angry.IsLocked ? SiteGuardMode.All
            : angry.IsBreakReleaseOpen ? SiteGuardMode.BreakRelease
            : angry.IsSessionActive ? SiteGuardMode.All
            : SiteGuardMode.Off;
        void SyncSiteGuard() => siteGuard.SetMode(GuardSiteMode());
        angry.LockChanged += () => Dispatcher.BeginInvoke(() => SyncSiteGuard());
        focusTimer.Changed += () => Dispatcher.BeginInvoke(() => SyncSiteGuard());
        // The scheduled start is resolved here so it exists (and is disposed with the container) from launch.
        sp.GetRequiredService<PomodoroSchedule>();
        // The chosen Angry desktop (saved in settings) is held while a focus is locked; see AngryDesktopLock.
        sp.GetRequiredService<AngryDesktopLock>().SetTargetDesktop(AngryDesktopLock.ParseDesktopId(holder.Current.PomodoroAngryDesktopId));
        siteGuard.SiteBlocked += site => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice($"{BlockedSites.DisplayName(site)} bloqueado", "Pomodoro raivoso ativo", "timer")));

        // The blocking extension must be enabled in every Edge/Chrome profile: otherwise sound off + inverted colors.
        if (!demo)
        {
            var guardWatchdog = sp.GetRequiredService<GuardExtensionWatchdogService>();
            guardWatchdog.Violation += problems => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Extensão de bloqueio desligada", GuardExtensionWatchdogService.DescribeForUser(problems), "timer")));
            guardWatchdog.Cleared += () => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Extensão de bloqueio ativa", "Som e cores restaurados", "timer")));
            guardWatchdog.Start();
        }

        // The phone side of Angry (block per focus and timed break, ack seal, token sync) lives in PhoneBlockFlow.
        _phoneBlock = new PhoneBlockFlow(
            sp.GetRequiredService<IPhoneBlockNotifier>(),
            sp.GetService<PhoneBlockAckListener>(),
            sp.GetService<PhoneTokenSyncListener>(),
            () => holder.Current,
            () => PhoneSessionSnapshot.From(angry, focusTimer),
            () => angry.IsSessionActive,
            notice => coordinator.Post(new IslandEvent.NoticeRaised(notice)),
            work => Dispatcher.BeginInvoke(work),
            token =>
            {
                Log.Information("Phone FCM token synced from the device");
                applier.Apply(holder.Current with { PhoneFcmToken = token });
            });
        _phoneBlock.Start();
        angry.LockChanged += _phoneBlock.Sync;
        focusTimer.Changed += _phoneBlock.Sync;
        // A settings edit made by hand while a focus runs (PC-02) is repaired by re-applying the in-memory settings.
        angry.LockChanged += () =>
        {
            if (angry.IsSessionActive) _settingsTamperWatch?.Start();
            else _settingsTamperWatch?.Stop();
        };
        // The Settings window locks the phone fields while a session is active.
        angry.LockChanged += () => Dispatcher.BeginInvoke(() =>
            (_settingsWindow?.DataContext as SettingsViewModel)?.NotifySecurityStateChanged());

        // An Angry session that was running when an update restarted the app continues from its saved time. It is restored
        // after the handlers above are wired (so the lock, phone block and desktop lock follow it) and before the weekly
        // routine checks the clock, which then does not start a second session.
        AngryLiveStateStore liveStore = sp.GetRequiredService<AngryLiveStateStore>();
        AngryResumeState? savedForUpdate = smoke ? null : angryResume.Take(DateTimeOffset.Now, AngryResumeMaxAge);
        if (savedForUpdate is not null)
        {
            angry.RestoreSession(savedForUpdate);
        }
        else if (!demo && !smoke && liveStore.TakeRestorable(DateTimeOffset.Now) is { } live)
        {
            // PC-02: settings.json is user-writable and may have been edited while the island was dead. The phone block
            // recorded in the live snapshot is authoritative for a session that was already running. Applied BEFORE the
            // restore below, so the LockChanged it raises starts the phone block with the flag already back on.
            if (live.PhoneBlockEnabled && !holder.Current.PhoneBlockEnabled)
                applier.Apply(holder.Current with { PhoneBlockEnabled = true });

            // No update in flight: the live snapshot written every 5 s recovers a focus after the island was killed from
            // the Task Manager (PC-01/PC-03). A stale or corrupted file was removed by TakeRestorable.
            angry.RestoreSession(live.ToResumeState());
            coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Foco retomado", "A sessão Angry continua de onde parou.", "timer")));
        }

        if (!demo && !smoke)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "pomodoro-session.json");
            _pomodoroContinuity = new PomodoroContinuity(focusTimer, angry, () => holder.Current,
                new PomodoroNormalSessionStore(path), text => coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Pomodoro", text, "timer"))));
            _pomodoroContinuity.Start(_window);
        }

        // Live state + hidden guardian: the state file is also the Angry handoff for SysGuard and the guardian process
        // survives the island being killed. Demo/smoke runs touch neither the file nor a second process.
        if (!demo)
        {
            _liveState = new AngryLiveStateWriter(angry, focusTimer, liveStore,
                sp.GetRequiredService<IIslandScheduler>(),
                new AngryGuardianLauncher(liveStore.Path, loggerFactory.CreateLogger<AngryGuardianLauncher>()),
                () => holder.Current.PhoneBlockEnabled,
                log: loggerFactory.CreateLogger<AngryLiveStateWriter>());
            _liveState.Start();

            if (sp.GetRequiredService<ISettingsStore>() is JsonSettingsStore settingsStore)
            {
                _settingsTamperWatch = new SettingsTamperWatch(settingsStore.Path);
                _settingsTamperWatch.ChangedExternally += OnSettingsChangedExternally;
                applier.Saved = () => _settingsTamperWatch?.NoteApplicationSave();
                if (angry.IsSessionActive) _settingsTamperWatch.Start();
            }
        }

        // Pomodoro -> toast (and sound when enabled), clipboard capture -> history, global hotkey -> clipboard panel.
        // The task link is resolved first so that its transition handler (which raises the task review) runs before the
        // handler below reads the pending review.
        var pomodoro = sp.GetRequiredService<PomodoroTimer>();
        var focusTasks = sp.GetRequiredService<PomodoroTaskLink>();
        focusTasks.TaskAssigned += task => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice("Tarefa vinculada", task.Title, "check")));
        focusTasks.TaskCompleted += task => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice("Tarefa concluída", task.Title, "check")));
        // The interlude window is big and topmost: over a fullscreen game or video it is in the way. While something
        // is fullscreen it is held back and shown when fullscreen ends, if it still asks something (start the next
        // phase, or review the task); an interlude that only announced an automatic change is dropped.
        PomodoroTransition? heldInterlude = null;
        PomodoroTransition? shownInterlude = null;
        bool FullscreenBlocksInterlude() => display.IsFullscreenAppActive && holder.Current.HideInFullscreen;
        bool StillRelevant(PomodoroTransition t) =>
            focusTasks.PendingReview is not null
            || (!t.AutoStarted && pomodoro.IsAwaitingNextPhase && pomodoro.Phase == t.Next);
        void ShowInterlude(PomodoroTransition t)
        {
            _pomodoroTransitionWindow?.Close();
            FocusTaskReview? review = focusTasks.PendingReview;
            // A finished plan normally has no interlude; a review still has to be asked.
            if (review is null && t.PlanFinished) return;
            if (_window is not { IsLoaded: true }) return;
            if (FullscreenBlocksInterlude())
            {
                heldInterlude = t;
                return;
            }
            var interlude = new PomodoroTransitionWindow(t, holder.Current.ReduceAnimations, pomodoro.SessionGoal,
                t.AutoStarted ? null : () =>
                {
                    if (pomodoro.IsAwaitingNextPhase && pomodoro.Phase == t.Next) pomodoro.Start();
                },
                review,
                answer =>
                {
                    switch (answer)
                    {
                        case TaskReviewAnswer.Completed: focusTasks.MarkReviewCompleted(); break;
                        case TaskReviewAnswer.KeepForNext: focusTasks.KeepForNextPomodoro(); break;
                        case TaskReviewAnswer.Release: focusTasks.ReleaseReview(); break;
                    }
                });
            _pomodoroTransitionWindow = interlude;
            shownInterlude = t;
            interlude.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_pomodoroTransitionWindow, interlude)) return;
                _pomodoroTransitionWindow = null;
                shownInterlude = null;
            };
            interlude.ShowOnIslandMonitor(_window);
        }
        pomodoro.Transitioned += t =>
        {
            coordinator.Post(new IslandEvent.NoticeRaised(PomodoroNotices.For(t)));
            if (PomodoroSoundSelection.For(t, holder.Current) is { } sound)
                sp.GetRequiredService<PomodoroSoundPlayer>().Play(sound);
            Dispatcher.BeginInvoke(() =>
            {
                heldInterlude = null;
                ShowInterlude(t);
            });
        };
        display.FullscreenChanged += (_, fullscreen) => Dispatcher.BeginInvoke(() =>
        {
            if (fullscreen && holder.Current.HideInFullscreen)
            {
                // A game or video went fullscreen over an open interlude: put it away until fullscreen ends.
                if (_pomodoroTransitionWindow is { } open && shownInterlude is { } t)
                {
                    heldInterlude = t;
                    open.Close();
                }
                return;
            }
            if (fullscreen || heldInterlude is not { } held) return;
            heldInterlude = null;
            if (StillRelevant(held)) ShowInterlude(held);
        });
        pomodoro.BreakApproaching += () => Dispatcher.BeginInvoke(() =>
        {
            if (!pomodoro.IsPreparingForBreak) return;
            if (coordinator.State.Mode == IslandMode.Expanded && holder.Current.ShelfWidgets.Contains("pomodoro")) return;
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Pausa em 30 segundos", "Conclua seu raciocínio; a pausa está chegando.", "timer", Urgent: true)));
        });
        var weeklyPomodoroSchedule = sp.GetRequiredService<PomodoroWeeklySchedule>();
        if (!smoke)
        {
            bool resumePromptOpen = false;
            void ShowResumePrompt()
            {
                if (resumePromptOpen) return;
                resumePromptOpen = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!weeklyPomodoroSchedule.HasPendingResumePrompt) return;
                        MessageBoxResult answer = MessageBox.Show(_window,
                            "A rotina semanal ficou pausada por um dia. Deseja reativá-la para hoje?",
                            "Rotina do Pomodoro", MessageBoxButton.YesNo, MessageBoxImage.Question);
                        weeklyPomodoroSchedule.AnswerResumePrompt(answer == MessageBoxResult.Yes);
                    }
                    finally { resumePromptOpen = false; }
                }), DispatcherPriority.ApplicationIdle);
            }
            weeklyPomodoroSchedule.ResumeConfirmationRequested += ShowResumePrompt;
            if (weeklyPomodoroSchedule.HasPendingResumePrompt) ShowResumePrompt();
        }
        if (!smoke) weeklyPomodoroSchedule.RefreshNow(); // Startup has now restored any active session.
        var clipboard = sp.GetRequiredService<IClipboardService>();
        var history = sp.GetRequiredService<ClipboardHistory>();
        // One background FIFO compresses screenshots away from the clipboard thread and bounds queued + in-flight
        // image input bytes. During a burst it drops the oldest pending images, keeping text order and the newest shot.
        var clipboardCaptureQueue = new ClipboardCaptureQueue(item =>
        {
            history.Add(item is { Kind: ClipboardKind.Image, ImageBytes: { } bytes }
                ? item with { ImageBytes = ClipboardImageCodec.Compress(bytes) }
                : item);
            return Task.CompletedTask;
        }, ex => Log.Error(ex, "Clipboard history processing failed"));
        _clipboardCaptureQueue = clipboardCaptureQueue;
        _clipboardItemCaptured = (_, item) =>
        {
            if (!holder.Current.ClipboardEnabled) return;
            long droppedBefore = clipboardCaptureQueue.DroppedImageCount;
            bool accepted = clipboardCaptureQueue.Enqueue(item);
            long dropped = clipboardCaptureQueue.DroppedImageCount - droppedBefore;
            if (item.Kind == ClipboardKind.Image && (!accepted || dropped > 0))
                Log.Debug("Clipboard image queue dropped {Count} older or oversized image(s)", dropped);
        };
        clipboard.ItemCaptured += _clipboardItemCaptured;
        try { clipboard.Start(); } catch (Exception ex) { Log.Error(ex, "Clipboard service failed to start"); }
        updates.Start(); // Checks GitHub once shortly after startup, then every few hours. Demo mode does nothing.
        if (!demo)
        {
            _hotkey = new GlobalHotkey(GlobalHotkey.ModControl | GlobalHotkey.ModAlt, 0x56 /* V */);
            _hotkey.Pressed += () => coordinator.Post(new IslandEvent.ClipboardRequested());
            if (!_hotkey.Register()) Log.Warning("Ctrl+Alt+V is already taken; clipboard hotkey disabled");
        }
        // Capture shortcuts (Ctrl+Alt+P / Ctrl+Alt+R). Not registered in demo mode, so a demo run cannot take the keys.
        if (!demo) sp.GetRequiredService<CaptureHotkeys>().Start();
        if (demo && soak is null && !smoke) StartDemo(sp);

        _sysGuard = new SysGuardHost(coordinator, enabled: !demo, sp.GetService<ClipboardReader>());
        _tray = new TrayIconService(
            openSettings: () => OpenSettings(holder, applier, monitors),
            resetPosition: () => applier.Apply(IslandPlacement.WithoutCustomPosition(holder.Current)),
            setPaused: paused => coordinator.Post(new IslandEvent.PausedChanged(paused)),
            exit: RequestQuit,
            openConnectDevices: () => _sysGuard?.OpenDevices(),
            openConnectPreview: () => _sysGuard?.OpenPreview(),
            openConnectDoctor: () => _sysGuard?.OpenDoctor(),
            toggleProtection: () => _sysGuard?.ToggleProtection(),
            changePassword: () => _sysGuard?.ChangePassword(),
            uninstallProtection: () => _sysGuard?.UninstallProtection(),
            repairProtection: () => _sysGuard?.RepairProtection(),
            protectionMenuOpening: () => _sysGuard?.RefreshProtectionStatus(),
            restartAsAdmin: RestartAsAdministrator);
        _sysGuard.AttachTray(_tray);
        _ = _sysGuard.StartAsync();

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnSystemTimeChanged;

        // Soak test (--soak): fake events for the given duration, then shut down. Its verdict is in the log.
        if (soak is { } soakDuration)
        {
            _soak = new SoakRunner(coordinator, sp.GetRequiredService<FakeMediaService>(),
                sp.GetRequiredService<FakeVolumeService>(), Dispatcher, soakDuration,
                () => Dispatcher.BeginInvoke(new Action(ShutdownAfterQuickNotesFlush)));
            _soak.Start();
        }

        // Last step of startup: the update script (if it just installed this version) waits for this confirmation and
        // restores the previous version without it. Demo and smoke runs are not installs and must not answer for one.
        if (!demo) ReportUpdateHandshake(coordinator);

        if (smoke)
        {
            // Runs the post-resume surface refresh (Nudge, then a re-show 1.5 s later) so the published build exercises it.
            var nudge = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
            nudge.Tick += (_, _) => { nudge.Stop(); _window?.Nudge(); };
            nudge.Start();

            var done = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
            done.Tick += (_, _) => { done.Stop(); Log.Information("Smoke test passed"); Shutdown(0); };
            done.Start();
        }
    }

    /// <summary>
    /// Confirms to a waiting update script that this version opened, and tells the user when the last update was rolled
    /// back or not installed (the script's reason goes to the log).
    /// </summary>
    private static void ReportUpdateHandshake(IslandCoordinator coordinator)
    {
        var handshake = new Island.Windows.Updates.UpdateHandshake();
        Version running = Island.Windows.Updates.GitHubUpdateService.RunningVersion(typeof(App).Assembly);
        if (handshake.ConfirmStartup(running)) Log.Information("Confirmed the startup of updated version {Version}", running);

        if (handshake.TakeOutcome() is not { } outcome) return;
        Log.Warning("Update {Tag} was not kept ({Kind}): {Reason}", outcome.Tag, outcome.Kind, outcome.Reason);
        coordinator.Post(new IslandEvent.NoticeRaised(outcome.RolledBack
            ? new Notice("Atualização desfeita", $"{outcome.Tag} não abriu; a versão anterior voltou.", "timer", Urgent: true)
            : new Notice("Atualização não instalada", $"{outcome.Tag} não foi copiada; nada mudou.", "timer", Urgent: true)));
    }

    /// <summary>Routes passive Windows signals through the coordinator's shared priorities and timer.</summary>
    private void OnSystemNoticeRaised(object? sender, Notice notice) =>
        _noticeCoordinator?.Post(new IslandEvent.NoticeRaised(notice));

    /// <summary>
    /// settings.json changed under a running app (the user edited it by hand during a focus). Put the in-memory values
    /// back — they are what the session is running with — and tell the user instead of silently accepting the tamper.
    /// </summary>
    private void OnSettingsChangedExternally()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_services?.GetService<SettingsHolder>() is not { } holder
                || _services.GetService<SettingsApplier>() is not { } applier) return;

            applier.Apply(holder.Current);
            _noticeCoordinator?.Post(new IslandEvent.NoticeRaised(new Notice(
                "Configuração alterada por fora",
                "As configurações em vigor foram reaplicadas; edite pela ilha.",
                "timer",
                Urgent: true)));
        }));
    }

    /// <summary>
    /// Reinicia a ilha elevada (UAC) a partir da bandeja: sobe a nova instância com
    /// --elevated-handoff (ela espera o mutex da instância única) e só então encerra esta.
    /// Cancelar o UAC não fecha nada. Os lançamentos normais continuam sem elevação de propósito:
    /// elevar o app inteiro quebraria o arrastar-e-soltar do Explorer (UIPI) e pediria UAC a cada logon.
    /// </summary>
    private async void RestartAsAdministrator()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            Log.Warning("Reiniciar como administrador: caminho do executável desconhecido");
            return;
        }

        if (_quitRequestInProgress) return;
        _quitRequestInProgress = true;
        bool launched = false;
        try
        {
            if (!await PrepareRecordingForHandoffAsync()) return;
            using var elevated = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = "--elevated-handoff",
            });
            if (elevated is null) return;
            launched = true;
            Log.Warning("Reiniciando como administrador (transferência para a nova instância elevada)");
            Shutdown();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // UAC cancelado: esta instância continua como está.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Não foi possível reiniciar como administrador");
        }
        finally
        {
            if (!launched) _services?.GetService<CaptureController>()?.CancelHandoffPreparation();
            _quitRequestInProgress = false;
        }
    }

    /// <summary>Quit from the island menu or tray. An active Angry session must finish or be unlocked during a focus first.</summary>
    private async void RequestQuit()
    {
        if (_quitRequestInProgress) return;
        _quitRequestInProgress = true;
        bool completed = false;
        try
        {
            if (!ConfirmNotLocked()) return;
            if (!await FlushQuickNotesBeforeShutdownAsync() || !await PrepareRecordingForHandoffAsync()) return;

            completed = true;
            Log.Warning("Saída solicitada pelo menu/bandeja");
            Shutdown();
        }
        finally
        {
            if (!completed) _services?.GetService<CaptureController>()?.CancelHandoffPreparation();
            _quitRequestInProgress = false;
        }
    }

    /// <summary>
    /// "Install update" from the island menu. An Angry session does not block it: the session is saved and the new process
    /// continues it (see <see cref="PrepareForUpdate"/>). Progress is shown as temporary notices; failures are logged and shown as a notice.
    /// </summary>
    private async Task InstallUpdateAsync(IUpdateService updates, IslandCoordinator coordinator, JsonAngryResumeStore angryResume)
    {
        if (_quitRequestInProgress) return;
        UpdateInfo? update = updates.Available;
        if (update is null)
        {
            // Nothing cached yet (background checks run on a long interval): check now, so choosing
            // "Install update" always leads somewhere instead of silently doing nothing.
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Checking for updates", "Update", "timer")));
            try
            {
                update = await updates.CheckAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Update check failed");
                coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Update failed", "See the logs", "timer")));
                return;
            }
            if (update is null)
            {
                coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Update", "You're up to date.", "timer")));
                return;
            }
        }
        if (_quitRequestInProgress) return;
        _quitRequestInProgress = true;
        bool launched = false;
        try
        {
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice($"Downloading {update.Tag}", "Update", "timer")));
            launched = await updates.InstallAsync(update, beforeLaunch: () => Dispatcher.InvokeAsync(async () =>
            {
                // No edits or new note windows may slip between this flush and process exit.
                _quickNotesWindowManager?.SetEditingEnabled(false);
                return await FlushQuickNotesBeforeShutdownAsync(reopenOnFailure: false)
                    && await PrepareRecordingForHandoffAsync()
                    && PrepareForUpdate(angryResume);
            }).Task.Unwrap());
            if (launched)
            {
                Log.Warning("Saída para instalar a atualização {Tag}", update.Tag);
                Shutdown(); // No awaits or fallible notifications after the helper has started.
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Installing update {Tag} failed", update.Tag);
            if (!launched) coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Update failed", "See the logs", "timer")));
        }
        finally
        {
            if (!launched)
            {
                // The update did not happen: put the guard back on this still-running session.
                _services?.GetService<CaptureController>()?.CancelHandoffPreparation();
                _liveState?.EnsureGuardian();
                _quickNotesWindowManager?.SetEditingEnabled(true);
                if (_quickNotesWindowManager?.HasSaveError == true) _quickNotesWindowManager.OpenNotes();
            }
            _quitRequestInProgress = false;
        }
    }

    private async Task<bool> PrepareRecordingForHandoffAsync()
    {
        CaptureController? capture = _services?.GetService<CaptureController>();
        if (capture is null || await capture.StopRecordingForHandoffAsync()) return true;

        _noticeCoordinator?.Post(new IslandEvent.NoticeRaised(new Notice(
            "Gravação ainda não está pronta", "Confira Capturas antes de tentar novamente", CaptureController.RecordGlyph)));
        return false;
    }

    // An Angry session saved before an update is taken again only this soon after, so an update that never relaunched cannot resume it later.
    private static readonly TimeSpan AngryResumeMaxAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The last check before an update replaces the app. An Angry session is saved for the new process to continue, so
    /// no phrase is asked. When it cannot be saved, the phrase is still required.
    /// </summary>
    private bool PrepareForUpdate(JsonAngryResumeStore angryResume)
    {
        // The update replaces the executable: the guardian must not reopen the old one mid-replacement (the new process
        // starts its own guardian when it restores the session). The live state is flushed before the save so a failed
        // update still has a fresh fallback.
        _liveState?.StopGuardian();
        _liveState?.Flush();
        if (_angry?.CaptureSession() is not { } session) return ConfirmNotLocked();
        return angryResume.TrySave(session, DateTimeOffset.Now) || ConfirmNotLocked();
    }

    private async Task<bool> FlushQuickNotesBeforeShutdownAsync(bool reopenOnFailure = true)
    {
        if (_quickNotesWindowManager is not { } notes) return true;

        await notes.FlushPendingSaveAsync();
        if (!notes.HasSaveError) return true;

        if (reopenOnFailure) notes.OpenNotes();
        return false;
    }

    private async void ShutdownAfterQuickNotesFlush()
    {
        try
        {
            if (await FlushQuickNotesBeforeShutdownAsync()) Shutdown();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not flush quick notes before soak shutdown");
        }
    }

    /// <summary>Asks the update source for a newer release and describes the outcome in one line. Never throws.</summary>
    private static async Task<string> CheckForUpdatesAsync(IUpdateService updates)
    {
        try
        {
            UpdateInfo? update = await updates.CheckAsync();
            return update is null ? "You're up to date." : $"{update.Tag} is available. Right-click the island and choose Install update.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Update check failed");
            return "Couldn't check for updates. Try again later.";
        }
    }

    /// <summary>"Check for updates" from the island menu: the outcome is a temporary notice.</summary>
    private static async Task CheckUpdatesFromMenuAsync(IUpdateService updates, IslandCoordinator coordinator)
    {
        coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Checking for updates", "Update", "timer")));
        string result = await CheckForUpdatesAsync(updates);
        coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Update", result, "timer")));
    }

    /// <summary>True when no Angry session is active, or when its phrase was entered during a locked focus.</summary>
    private bool ConfirmNotLocked() => _angry is not { IsSessionActive: true } || UnlockWindow.ShowFor(_angry);

    private void OpenSettings(SettingsHolder holder, SettingsApplier applier, MonitorService monitors)
    {
        if (_settingsWindow is null)
        {
            var names = monitors.GetMonitors()
                .Select(m => $"Monitor {m.Index + 1}{(m.IsPrimary ? " (primary)" : "")} - {m.Width}x{m.Height}")
                .ToList();
            var phone = _services!.GetRequiredService<IPhoneBlockNotifier>();
            var updates = _services!.GetRequiredService<IUpdateService>();
            var svm = new SettingsViewModel(holder.Current, names, applier.Apply, (span, token) => phone.NotifyAsync(span, token),
                () => CheckForUpdatesAsync(updates), () => holder.Current,
                _services!.GetRequiredService<PomodoroSoundPlayer>().Play,
                securityLocked: () => _angry?.IsSessionActive == true,
                // Turning the phone block off outside a session needs a typed phrase (PC-02): one click is not enough.
                confirmSecurityChange: () => SecurityConfirmWindow.Confirm(_settingsWindow, "desligar o bloqueio do celular"));
            _settingsWindow = new SettingsWindow(svm);
            // Closing really closes it, so its visual tree is freed instead of sitting hidden for the app's lifetime.
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.ShowOrActivate();
    }

    private void OnDisplayChanged(object? s, EventArgs e) => Dispatcher.BeginInvoke(() => _window?.Nudge());

    private void OnSessionSwitch(object? s, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock) Dispatcher.BeginInvoke(() => _window?.Nudge());
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            Dispatcher.BeginInvoke(() => _pomodoroContinuity?.Lock());
            StopRecordingFor("a sessão do Windows foi bloqueada");
        }
    }

    /// <summary>
    /// A screen recording must not keep capturing the lock screen or a sleeping machine: stop it and finalize the file,
    /// and say why. Fire-and-forget; the controller's own timeout and notices cover a slow finalize.
    /// </summary>
    private void StopRecordingFor(string reason)
    {
        if (_services?.GetService<CaptureController>() is not { } capture) return;
        if (capture.Phase is not (RecordingPhase.Starting or RecordingPhase.Recording)) return;

        Log.Information("Stopping the screen recording: {Reason}", reason);
        _ = StopAsync();

        async Task StopAsync()
        {
            try
            {
                if (await capture.StopRecordingAsync().ConfigureAwait(false))
                    _noticeCoordinator?.Post(new IslandEvent.NoticeRaised(new Notice(
                        "Gravação parada", $"Salva porque {reason}", CaptureController.RecordGlyph)));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Stopping the screen recording failed");
            }
        }
    }

    private void OnPowerModeChanged(object? s, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            StopRecordingFor("o computador entrou em suspensão");
            Dispatcher.Invoke(() => _pomodoroContinuity?.Suspend());
            return;
        }
        if (e.Mode != PowerModes.Resume) return;
        Dispatcher.BeginInvoke(() => _pomodoroContinuity?.Resume());
        Dispatcher.BeginInvoke(() => _window?.Nudge());
        Dispatcher.BeginInvoke(new Action(() => _services?.GetService<PomodoroWeeklySchedule>()?.RefreshNow()));
    }

    private void OnSystemTimeChanged(object? s, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => _services?.GetService<PomodoroWeeklySchedule>()?.RefreshNow()));

    /// <summary>Demo: a looping fake playlist plus periodic volume changes, so every state can be seen without real media.</summary>
    private void StartDemo(IServiceProvider sp)
    {
        var media = sp.GetRequiredService<FakeMediaService>();
        var vol = sp.GetRequiredService<FakeVolumeService>();
        var progress = sp.GetRequiredService<FakeProgressFeed>();
        media.SetPlaylist(
            new MediaInfo("Blue Hour", "Nova Coast", null, true, TimeSpan.FromSeconds(83), TimeSpan.FromSeconds(214), "demo"),
            new MediaInfo("Glass Tides", "Nova Coast", null, true, TimeSpan.Zero, TimeSpan.FromSeconds(187), "demo"));
        var hist = sp.GetRequiredService<ClipboardHistory>();
        hist.Add(ClipboardItem.FromText("Meet at the studio at four. Bring the new cut."));
        hist.Add(ClipboardItem.FromText("#1219ED"));
        hist.Add(ClipboardItem.FromText("https://weeknight.kitchen/nachos"));
        hist.Add(ClipboardItem.FromText("A better clipboard?"));
        int n = 0;
        _demoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _demoTimer.Tick += (_, _) =>
        {
            n++;
            media.Tick(TimeSpan.FromSeconds(1));
            if (n % 30 == 5) coordinatorNotice("Caps Lock ativado", "Letras maiúsculas", "caps-on");
            if (n % 30 == 10) coordinatorNotice("Caps Lock desativado", "Letras minúsculas", "caps-off");
            if (n % 30 == 15) coordinatorNotice("Bluetooth conectado", "Fones de ouvido", "bluetooth-on");
            if (n % 30 == 20) coordinatorNotice("Bluetooth desconectado", "Fones de ouvido", "bluetooth-off");
            if (n % 30 == 25) coordinatorNotice("USB conectado", "Dispositivo de armazenamento", "usb-on");
            if (n % 30 == 0) coordinatorNotice("USB removido", "Dispositivo de armazenamento", "usb-off");
            if (n % 12 == 0) vol.SetLevel(vol.Current.Level >= 90 ? 30 : vol.Current.Level + 15);
            if (n % 40 == 0) _ = media.NextAsync();
            // Demo task: climbs from 0 to 100 in about 12 s, then finishes. A new id every 30 s cycle.
            int step = n % 30;
            string taskId = $"demo-{n / 30}";
            if (step == 1) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Running, 0.0, null, "SuperPrograma"));
            else if (step is >= 2 and <= 13) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Running, (step - 1) * 100.0 / 12.0, null, "SuperPrograma"));
            else if (step == 14) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Done, 100.0, "Corte concluído", "SuperPrograma"));
        };
        _demoTimer.Start();

        void coordinatorNotice(string title, string subtitle, string glyph) =>
            sp.GetRequiredService<IslandCoordinator>().Post(new IslandEvent.NoticeRaised(new Notice(title, subtitle, glyph)));
    }

    /// <summary>Parses <c>--soak</c> (10 minutes) or <c>--soak=minutes</c>. Returns null when no soak run is requested.</summary>
    private static TimeSpan? ParseSoak(string[] args)
    {
        const double DefaultMinutes = 10;
        foreach (string arg in args)
        {
            if (arg == "--soak") return TimeSpan.FromMinutes(DefaultMinutes);
            if (!arg.StartsWith("--soak=", StringComparison.OrdinalIgnoreCase)) continue;

            string value = arg["--soak=".Length..];
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
                && minutes > 0 && minutes <= 24 * 60)
            {
                return TimeSpan.FromMinutes(minutes);
            }

            Log.Warning("Invalid --soak value '{Value}'; using {Default} minutes", value, DefaultMinutes);
            return TimeSpan.FromMinutes(DefaultMinutes);
        }
        return null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // WPF can deadlock while it destroys a window that holds the mouse capture (the stylus code waits for its pen
        // thread, already gone). The process then lingers without a window and keeps the install folder locked, so an
        // update can never replace it. Release the capture first, and force the exit if shutdown still hangs.
        Mouse.Capture(null);
        int exitCode = e.ApplicationExitCode;
        new Thread(() => { Thread.Sleep(TimeSpan.FromSeconds(5)); Environment.Exit(exitCode); })
        { IsBackground = true, Name = "Island.ExitWatchdog" }.Start();

        if (_clipboardItemCaptured is { } clipboardHandler &&
            _services?.GetService<IClipboardService>() is { } clipboardService)
        {
            clipboardService.ItemCaptured -= clipboardHandler;
            _clipboardItemCaptured = null;
        }
        if (_clipboardCaptureQueue is { } clipboardQueue)
        {
            clipboardQueue.DiscardPending();
            _ = clipboardQueue.DisposeAsync();
        }

        foreach (var source in _systemNoticeSources)
        {
            source.NoticeRaised -= OnSystemNoticeRaised;
            source.Dispose();
        }
        _noticeCoordinator = null;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnSystemTimeChanged;
        _demoTimer?.Stop();
        _pomodoroContinuity?.Dispose();
        _soak?.Dispose();
        _liveState?.Dispose();
        _phoneBlock?.Dispose();
        _settingsTamperWatch?.Dispose();
        _hotkey?.Dispose();
        _quickNotesHotkey?.Dispose();
        _sysGuard?.Dispose();
        _tray?.Dispose();
        _quickNotesWindowManager?.CloseForShutdown();
        _settingsWindow?.CloseForShutdown();
        _pomodoroTransitionWindow?.Close();
        _window?.Close();
        _services?.Dispose();
        _guard?.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
