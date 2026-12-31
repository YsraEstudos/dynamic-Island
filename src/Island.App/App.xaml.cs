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
using Island.Core.Mental;
using Island.Core.Models;
using Island.Core.Notes;
using Island.Core.Performance;
using Island.Windows.Configuration;
using Island.Windows.Display;
using Island.Windows.Guardian;
using Island.Windows.Mental;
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
    private KeepAliveLauncher? _keepAlive;
    private PomodoroContinuity? _pomodoroContinuity;
    private PhoneBlockFlow? _phoneBlock;
    private SettingsTamperWatch? _settingsTamperWatch;
    private FullscreenRecheckScheduler? _fullscreenRecheck;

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

        // --keepalive <pidPai> <stopFile>: headless companion that reopens the island if killed outside an
        // intentional shutdown/update/session-end, with no window, no Angry mode, and no site blocking.
        if (KeepAliveHost.IsKeepAliveInvocation(e.Args))
        {
            Environment.Exit(KeepAliveHost.Run(e.Args));
            return;
        }

        // Fusão com o SysGuard: os modos do Connect e a limpeza do bloqueio antigo rodam no mesmo exe, sem janela da ilha.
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
            ShutdownIsland(1);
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
        SessionEnding += (_, _) =>
        {
            _keepAlive?.StopForExit();
            _window?.AllowCloseForShutdown();
            WriteExitTrace("SessionEnding", argText);
        };
    }

    private static void WriteExitTrace(string kind, string args)
    {
        try
        {
            string dir = AppPaths.LogsDirectory;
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
                ShutdownIsland();
                return;
            }
        }

        // Software rendering: the island is a small layered window, and the GPU path costs far more than it saves.
        // It loads the display driver (about 60 MB private memory and 1,200 handles here) and reads every frame back
        // from the GPU, which used more CPU than rasterizing the pill directly. Must be set before the first window.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var logDir = AppPaths.LogsDirectory;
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
            if (smoke) ShutdownIsland(1);
        };

        TimeSpan? soak = ParseSoak(e.Args);
        bool demo = e.Args.Contains("--demo") || soak is not null || smoke;
        _services = ServiceRegistration.Build(demo, loggerFactory);
        var sp = _services;

        // Start native headless keep-alive before any modal dialog (e.g. PomodoroContinuity recovery prompt)
        // or slow async initialization so killing the island at any point reopens it with zero script windows.
        if (!demo)
        {
            _keepAlive = new KeepAliveLauncher(
                AppPaths.DataFile("keepalive-stop.flag"),
                loggerFactory.CreateLogger<KeepAliveLauncher>());
            _keepAlive.Start();
        }

        // GameNotes: the foreground game is tracked from launch, so its notes are ready when the widget or Ctrl+Alt+G opens them.
        sp.GetRequiredService<IForegroundGameTracker>().Start();
        sp.GetRequiredService<GameNotesHotkeyController>().Start();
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
        if (!demo)
        {
            // Reconcile the Run key with the saved setting off the UI thread: the key can be deleted (msconfig)
            // or point at an old install folder after the app is moved.
            // Old installs start the island through the blocker's machine-wide Run entry, which the cleanup deletes:
            // keep the island starting with Windows through its own per-user entry.
            if (!holder.Current.StartWithWindows && SysGuard.LegacySysGuardRemoval.HasLegacyAutostart())
                sp.GetRequiredService<SettingsApplier>().Apply(holder.Current with { StartWithWindows = true });
            bool startWithWindows = holder.Current.StartWithWindows;
            StartupRegistrationReconciler startupReconciler =
                StartupRegistrationReconciler.Real(loggerFactory.CreateLogger<StartupRegistrationReconciler>());
            _ = Task.Run(() => startupReconciler.Reconcile(startWithWindows));
        }
        var monitors = sp.GetRequiredService<MonitorService>();
        var media = sp.GetRequiredService<IMediaService>();
        var volume = sp.GetRequiredService<IVolumeService>();
        var display = sp.GetRequiredService<IDisplayService>();
        _fullscreenRecheck = new FullscreenRecheckScheduler(
            display, ApplyFullscreenRecheck, Dispatcher, loggerFactory.CreateLogger<FullscreenRecheckScheduler>());
        var coordinator = sp.GetRequiredService<IslandCoordinator>();

        var applier = sp.GetRequiredService<SettingsApplier>();
        var vm = sp.GetRequiredService<IslandViewModel>();
        var updates = sp.GetRequiredService<IUpdateService>();
        var angryResume = sp.GetRequiredService<JsonAngryResumeStore>();
        _window = new IslandWindow(vm, monitors, sp.GetRequiredService<Func<IslandSettings>>(), applier.Apply, () => updates.Available);
        if (sp.GetRequiredService<IDisplayService>() is Island.Windows.Display.FullscreenDetector detector)
            _window.SourceInitialized += (_, _) => detector.OverlayWindow = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
        applier.Applied = () => Dispatcher.BeginInvoke(() =>
        {
            _window?.ApplySettings();
            _quickNotesHotkey?.SetEnabled(holder.Current.QuickNotesHotkeyEnabled);
        });
        // The change stays applied in memory; tell the user it will not survive a restart until a later save works.
        applier.SaveFailed = _ =>
        {
            _settingsTamperWatch?.CancelApplicationSave();
            coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Configurações não foram salvas", "A mudança vale até fechar a ilha; tente de novo.", NoticeGlyphs.Timer, Urgent: true)));
        };
        _quickNotesHotkey.SetEnabled(holder.Current.QuickNotesHotkeyEnabled);
        _window.OpenSettingsRequested += () => OpenSettings(holder, applier, monitors);
        // Mental bridge (Rotina Blindada): on-demand HTTPS server (does NOT start at launch).
        var mentalBridge = sp.GetRequiredService<MentalBridgeServer>();
        void OpenMentalSite()
        {
            if (demo)
            {
                coordinator.Post(new IslandEvent.NoticeRaised(
                    new Notice("Rotina Blindada", "Indisponível no modo demo", NoticeGlyphs.Timer)));
                return;
            }
            if (mentalBridge.Start())
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = mentalBridge.BaseUrl, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Could not open Rotina Blindada URL {Url}", mentalBridge.BaseUrl);
                    coordinator.Post(new IslandEvent.NoticeRaised(
                        new Notice("Rotina Blindada", "Não foi possível abrir o navegador.", NoticeGlyphs.Timer)));
                }
            }
            else
            {
                coordinator.Post(new IslandEvent.NoticeRaised(
                    new Notice("Rotina Blindada", "Não foi possível iniciar o servidor HTTPS local.", NoticeGlyphs.Timer)));
            }
        }
        void StopMentalSite() => mentalBridge.Stop();

        _window.OpenTasksRequested += () =>
        {
            PomodoroTaskLink tasks = sp.GetRequiredService<PomodoroTaskLink>();
            FocusTasksWindow.ShowFor(tasks.Board, tasks, holder.Current.ReduceAnimations, _window);
        };
        _window.OpenMentalSiteRequested += OpenMentalSite;
        _window.StopMentalSiteRequested += StopMentalSite;
        _window.InstallUpdateRequested += () => _ = InstallUpdateAsync(updates, coordinator, angryResume);
        _window.CheckUpdateRequested += () => _ = CheckUpdatesFromMenuAsync(updates, coordinator);
        _window.TaskbarRecreated += () => _tray?.Refresh();
        // O orbit pede o envio ao outro PC; o handler lê _sysGuard no disparo (criado mais abaixo na inicialização).
        _window.SendToPeerRequested += paths => _sysGuard?.SendPathsToPeer(paths);
        _window.Show();

        // Notes read disk in the background after the first frame is painted; the widgets refresh on Changed.
        _ = InitializeQuickNotesAsync(sp.GetRequiredService<QuickNotesService>());
        _ = InitializeGameNotesAsync(sp.GetRequiredService<GameNotesService>());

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
            new Notice($"{BlockedSites.DisplayName(site)} bloqueado", "Pomodoro raivoso ativo", NoticeGlyphs.Timer)));

        // Event-driven WM_CLOSE enforcer (zero idle polling).
        mentalBridge.RunningChanged += running => Dispatcher.BeginInvoke(() =>
        {
            _window?.SetMentalSiteRunning(running);
            _tray?.SetMentalSiteRunning(running);
        });

        if (!demo)
        {
            var mentalTracker = sp.GetRequiredService<MentalTracker>();
            var mentalEnforcer = sp.GetRequiredService<MentalWindowEnforcer>();

            mentalTracker.DebtCreated += debt => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice(
                    debt.Reason == MentalRules.ReasonOuviSupremo
                        ? "Cérebro supremo registrado"
                        : "Desespero expirado",
                    $"R$ {debt.AmountBrl:0} pendentes para {debt.Recipient}",
                    NoticeGlyphs.Timer)));

            mentalEnforcer.WindowClosed += label => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice(
                    $"{label} fechado",
                    label.StartsWith("Twitter/X", StringComparison.OrdinalIgnoreCase)
                        ? label
                        : "Conteúdo bloqueado pelo Dynamic Island",
                    NoticeGlyphs.Timer)));

            mentalEnforcer.Start();
            // Let Twitter/X stay open during Angry Pomodoro only when not banned, balance > 0, and session active.
            siteGuard.SetAllowSitePredicate(siteName =>
                string.Equals(siteName, "Twitter/X", StringComparison.OrdinalIgnoreCase)
                && !mentalTracker.IsTwitterBanned(DateTimeOffset.UtcNow)
                && mentalTracker.SecondsRemaining > 0
                && mentalTracker.IsTwitterSessionActive);
        }

        // The blocking extension must be enabled in every Edge/Chrome profile: otherwise sound off + inverted colors.
        if (!demo)
        {
            var guardWatchdog = sp.GetRequiredService<GuardExtensionWatchdogService>();
            guardWatchdog.Violation += problems => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Extensão de bloqueio desligada", GuardExtensionWatchdogService.DescribeForUser(problems), NoticeGlyphs.Timer)));
            guardWatchdog.Cleared += () => coordinator.Post(new IslandEvent.NoticeRaised(
                new Notice("Extensão de bloqueio ativa", "Som e cores restaurados", NoticeGlyphs.Timer)));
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
                new Notice("Foco retomado", "A sessão Angry continua de onde parou.", NoticeGlyphs.Timer)));
        }

        if (!demo && !smoke)
        {
            string path = AppPaths.DataFile("pomodoro-session.json");
            _pomodoroContinuity = new PomodoroContinuity(focusTimer, angry, () => holder.Current,
                new PomodoroNormalSessionStore(path), text => coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Pomodoro", text, NoticeGlyphs.Timer))));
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
                applier.Saving = () => _settingsTamperWatch?.BeginApplicationSave();
                applier.Saved = () => _settingsTamperWatch?.NoteApplicationSave();
                if (angry.IsSessionActive) _settingsTamperWatch.Start();
            }
        }

        // Pomodoro -> quick island notice (and sound when enabled), clipboard capture -> history, global hotkey ->
        // clipboard panel. There is no fullscreen transition window: phase changes only raise the capsule notice
        // below; in manual mode the next phase waits for Iniciar on the island widget.
        var pomodoro = sp.GetRequiredService<PomodoroTimer>();
        var focusTasks = sp.GetRequiredService<PomodoroTaskLink>();
        focusTasks.TaskAssigned += task => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice("Tarefa vinculada", task.Title, NoticeGlyphs.Check)));
        focusTasks.TaskCompleted += task => coordinator.Post(new IslandEvent.NoticeRaised(
            new Notice("Tarefa concluída", task.Title, NoticeGlyphs.Check)));
        pomodoro.Transitioned += t =>
        {
            coordinator.Post(new IslandEvent.NoticeRaised(PomodoroNotices.For(t)));
            if (PomodoroSoundSelection.For(t, holder.Current) is { } sound)
                sp.GetRequiredService<PomodoroSoundPlayer>().Play(sound);
        };
        pomodoro.BreakApproaching += () => Dispatcher.BeginInvoke(() =>
        {
            if (!pomodoro.IsPreparingForBreak) return;
            if (coordinator.State.Mode == IslandMode.Expanded && holder.Current.ShelfWidgets.Contains("pomodoro")) return;
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Pausa em 30 segundos", "Conclua seu raciocínio; a pausa está chegando.", NoticeGlyphs.Timer, Urgent: true)));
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

        if (!demo)
        {
            try
            {
                if (StartMenuShortcut.EnsureForInstalledApp()) Log.Information("Start Menu shortcut created or updated");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Start Menu shortcut failed");
            }
        }

        _sysGuard = new SysGuardHost(coordinator, enabled: !demo, sp.GetService<ClipboardReader>());
        _tray = new TrayIconService(
            openSettings: () => OpenSettings(holder, applier, monitors),
            resetPosition: () => applier.Apply(IslandPlacement.WithoutCustomPosition(holder.Current)),
            setPaused: paused => coordinator.Post(new IslandEvent.PausedChanged(paused)),
            openConnectDevices: () => _sysGuard?.OpenDevices(),
            openConnectPreview: () => _sysGuard?.OpenPreview(),
            openConnectDoctor: () => _sysGuard?.OpenDoctor(),
            restartAsAdmin: RestartAsAdministrator,
            openMentalSite: OpenMentalSite,
            stopMentalSite: StopMentalSite);
        _ = _sysGuard.StartAsync();

        _onBattery = IsOnBattery();
        ApplyPowerState();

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
            done.Tick += (_, _) => { done.Stop(); Log.Information("Smoke test passed"); ShutdownIsland(0); };
            done.Start();
        }
    }
}
