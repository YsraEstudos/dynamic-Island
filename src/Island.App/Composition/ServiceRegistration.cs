using System.IO;
using Island.App.ViewModels;
using Island.App.Widgets;
using Island.App.Shell;
using Island.Core.Clipboard;
using Island.Core.Calendar;
using Island.Core.Budgets;
using Island.Core.GameNotes;
using Island.Core.Idle;
using Island.Core.Capture;
using Island.Core.Mental;
using Island.Core.Notes;
using Island.Core.Performance;
using Island.Core.Pomodoro;
using Island.Core.Progress;
using Island.Core.Shelf;
using Island.Core.Tasks;
using Island.Windows.Clipboard;
using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Models;
using Island.Core.Tools.FocusSounds;
using Island.Windows.Audio;
using Island.Windows.Configuration;
using Island.Windows.Calendar;
using Island.Windows.Capture;
using Island.Windows.Budgets;
using Island.Windows.Notes;
using Island.Windows.GameNotes;
using Island.Windows.Display;
using Island.Windows.Devices;
using Island.Windows.Focus;
using Island.Windows.Input;
using Island.Windows.Media;
using Island.Windows.Mental;
using Island.Windows.Performance;
using Island.Windows.Phone;
using Island.Windows.Progress;
using Island.Windows.Tasks;
using Island.Windows.VirtualDesktops;
using Island.Windows.Updates;
using Island.Windows.Weather;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Island.App.Composition;

/// <summary>Holds the live settings; everything reads through <see cref="Current"/> so changes apply immediately.</summary>
public sealed class SettingsHolder(IslandSettings initial)
{
    public IslandSettings Current { get; set; } = initial;
}

/// <summary>
/// Single place that updates live settings, persists them and tells the window to re-apply.
/// The new values take effect immediately even when the save fails; the failure is reported through
/// <see cref="SaveFailed"/> and the next <see cref="Apply"/> simply tries to save again.
/// </summary>
public sealed class SettingsApplier(SettingsHolder holder, ISettingsStore store, ILogger<SettingsApplier> log)
{
    private bool _saveFailing;

    public Action? Applied { get; set; }

    /// <summary>Raised right before the store write, so watchers can ignore the app's own in-flight save.</summary>
    public Action? Saving { get; set; }

    /// <summary>
    /// Raised right after a save this process made succeeded, so the settings tamper watch can tell it from a hand edit.
    /// Not raised when the save fails: the file did not change, and re-snapshotting it would hide an external edit.
    /// </summary>
    public Action? Saved { get; set; }

    /// <summary>
    /// Raised when saving starts failing (once per run of failures, not on every attempt). The in-memory values stay applied.
    /// </summary>
    public Action<Exception>? SaveFailed { get; set; }

    /// <summary>True while the last save attempt failed: what is on disk differs from what is running.</summary>
    public bool IsSaveFailing => _saveFailing;

    public void Apply(IslandSettings s)
    {
        bool startupChanged = holder.Current.StartWithWindows != s.StartWithWindows;
        holder.Current = s;
        try { Saving?.Invoke(); } catch (Exception ex) { log.LogDebug(ex, "Settings saving handler failed"); }
        Persist(s);
        if (startupChanged)
        {
            try { Island.Windows.Shell.StartupRegistration.Set(s.StartWithWindows); }
            catch (Exception ex) { log.LogWarning(ex, "Startup registration failed"); }
        }
        Applied?.Invoke();
    }

    private void Persist(IslandSettings s)
    {
        try
        {
            store.Save(s);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Saving settings failed");
            bool firstFailure = !_saveFailing;
            _saveFailing = true;
            if (firstFailure)
            {
                try { SaveFailed?.Invoke(ex); } catch (Exception handlerEx) { log.LogDebug(handlerEx, "Settings save-failed handler failed"); }
            }
            return;
        }

        if (_saveFailing) log.LogInformation("Saving settings works again");
        _saveFailing = false;
        try { Saved?.Invoke(); } catch (Exception ex) { log.LogDebug(ex, "Settings saved handler failed"); }
    }
}

public static class ServiceRegistration
{
    public static ServiceProvider Build(bool demo, ILoggerFactory loggerFactory)
    {
        var s = new ServiceCollection();
        Configure(s, demo, loggerFactory);
        return s.BuildServiceProvider();
    }

    /// <summary>Registers every service. Split from <see cref="Build"/> so tests can validate the whole graph (ValidateOnBuild).</summary>
    public static void Configure(IServiceCollection s, bool demo, ILoggerFactory loggerFactory) =>
        Configure(s, demo, loggerFactory, dataDirectory: null);

    /// <summary>
    /// Registers every service. <paramref name="dataDirectory"/> lets tests redirect all file-backed stores to a
    /// temporary folder; production and the public overload keep the default %LocalAppData%\DynamicIsland.
    /// </summary>
    internal static void Configure(IServiceCollection s, bool demo, ILoggerFactory loggerFactory, string? dataDirectory)
    {
        string DataFile(string name) => dataDirectory is null ? Island.Windows.Shell.AppPaths.DataFile(name) : Path.Combine(dataDirectory, name);

        s.AddSingleton(loggerFactory);
        s.AddSingleton(typeof(ILogger<>), typeof(Logger<>));

        s.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore(dataDirectory));
        s.AddSingleton<IQuickNotesStore>(sp => new JsonQuickNotesStore(directory: dataDirectory, log: sp.GetService<ILogger<JsonQuickNotesStore>>()));
        s.AddSingleton<QuickNotesService>();
        s.AddSingleton(sp => new QuickNotesWindowManager(
            sp.GetRequiredService<QuickNotesService>(), () => sp.GetRequiredService<SettingsHolder>().Current.ReduceAnimations));
        s.AddSingleton<IQuickNotesWindowHost>(sp => sp.GetRequiredService<QuickNotesWindowManager>());
        // GameNotes
        if (demo)
        {
            s.AddSingleton<IGameNotesStore>(_ => new InMemoryGameNotesStore(DemoGameNotes.Seed()));
            s.AddSingleton<IForegroundGameTracker>(_ => new FakeForegroundGameTracker(DemoGameNotes.InitialGame));
        }
        else
        {
            s.AddSingleton<IGameNotesStore>(sp => new JsonGameNotesStore(dataDirectory, sp.GetService<ILogger<JsonGameNotesStore>>()));
            s.AddSingleton<IForegroundGameTracker>(sp => new WinEventForegroundGameTracker(
                () => sp.GetRequiredService<SettingsHolder>().Current.GameProcesses,
                sp.GetService<ILogger<WinEventForegroundGameTracker>>()));
        }
        s.AddSingleton<GameNotesService>();
        s.AddSingleton(sp => new GameNotesWindowManager(
            sp.GetRequiredService<GameNotesService>(), () => sp.GetRequiredService<SettingsHolder>().Current.ReduceAnimations));
        s.AddSingleton<IGameNotesWindowHost>(sp => sp.GetRequiredService<GameNotesWindowManager>());
        s.AddSingleton<GameNotesHotkeyController>();
        s.AddSingleton<IBudgetStore>(_ => new JsonBudgetStore(dataDirectory));
        s.AddSingleton(sp => new BudgetBook(sp.GetRequiredService<IBudgetStore>()));
        s.AddSingleton<BudgetWindowManager>();
        s.AddSingleton<IBudgetWindowHost>(sp => sp.GetRequiredService<BudgetWindowManager>());
        s.AddSingleton<ICalendarStore>(_ => new JsonCalendarStore(dataDirectory));
        s.AddSingleton<CalendarAgenda>();
        // Tarefas do foco: criadas pelo usuário, vinculadas ao pomodoro atual e revisadas no fim do foco.
        if (demo) s.AddSingleton<IFocusTaskStore>(_ => new InMemoryFocusTaskStore());
        else s.AddSingleton<IFocusTaskStore>(_ => new JsonFocusTaskStore(dataDirectory));
        s.AddSingleton(sp => new FocusTaskBoard(sp.GetRequiredService<IFocusTaskStore>()));
        s.AddSingleton(sp => new PomodoroTaskLink(
            sp.GetRequiredService<PomodoroTimer>(), sp.GetRequiredService<FocusTaskBoard>()));
        s.AddSingleton(sp => new SettingsHolder(sp.GetRequiredService<ISettingsStore>().Load()));
        s.AddSingleton<Func<IslandSettings>>(sp => () => sp.GetRequiredService<SettingsHolder>().Current);
        // A scheduled callback that throws is logged instead of ending the process (it runs on a thread-pool timer).
        s.AddSingleton<IIslandScheduler>(sp =>
        {
            ILogger<SystemIslandScheduler> log = sp.GetRequiredService<ILogger<SystemIslandScheduler>>();
            return new SystemIslandScheduler(ex => log.LogError(ex, "A scheduled callback failed"));
        });
        s.AddSingleton<MonitorService>();

        if (demo)
        {
            s.AddSingleton<FakeMediaService>();
            s.AddSingleton<FakeVolumeService>();
            s.AddSingleton<FakeDisplayService>();
            s.AddSingleton<FakeColorFilterService>();
            s.AddSingleton<IMediaService>(sp => sp.GetRequiredService<FakeMediaService>());
            s.AddSingleton<IVolumeService>(sp => sp.GetRequiredService<FakeVolumeService>());
            s.AddSingleton<IColorFilterService>(sp => sp.GetRequiredService<FakeColorFilterService>());
            s.AddSingleton<IDisplayService>(sp => sp.GetRequiredService<FakeDisplayService>());
        }
        else
        {
            s.AddSingleton<ISystemNoticeSource, WindowsCapsLockNoticeSource>();
            s.AddSingleton<ISystemNoticeSource, WindowsDeviceNoticeSource>();
            s.AddSingleton<IMediaService, WindowsMediaService>();
            s.AddSingleton<IVolumeService, WindowsVolumeService>();
            s.AddSingleton<IColorFilterService, WindowsColorFilterService>();
            s.AddSingleton<IDisplayService>(sp => new FullscreenDetector(
                sp.GetService<ILogger<FullscreenDetector>>(),
                () => sp.GetRequiredService<SettingsHolder>().Current.GameProcesses));
        }

        if (demo) s.AddSingleton<IPhoneBlockNotifier, FakePhoneBlockNotifier>();
        else
        {
            string? fcmKeyPath = dataDirectory is null ? null : DataFile("fcm-service-account.json");
            s.AddSingleton<IPhoneBlockNotifier>(sp => new FcmPhoneBlockNotifier(
                FcmPhoneBlockNotifier.CreateHttpClient(), keyPath: fcmKeyPath,
                log: sp.GetService<ILogger<FcmPhoneBlockNotifier>>()));
            // Ack stream of the phone (ntfy topic derived from the FCM token). Only the real app confirms blocks with it.
            s.AddSingleton(sp => new PhoneBlockAckListener(PhoneBlockAckListener.CreateHttpClient(),
                log: sp.GetService<ILogger<PhoneBlockAckListener>>()));
            // Token sync: the phone publishes its (rotating) FCM token under a topic derived from the Firebase project
            // id, so reinstalling the app no longer needs the token to be copied into the settings by hand.
            s.AddSingleton(sp => new PhoneTokenSyncListener(
                PhoneTokenSyncListener.CreateHttpClient(),
                FcmPhoneBlockNotifier.ReadProjectId(fcmKeyPath) ?? string.Empty,
                log: sp.GetService<ILogger<PhoneTokenSyncListener>>()));
        }

        s.AddSingleton<SettingsApplier>();
        s.AddSingleton<PomodoroTimer>();
        s.AddSingleton<Island.App.Audio.PomodoroSoundPlayer>();
        s.AddSingleton<AngryPomodoro>();
        // Virtual desktops: demo uses the in-memory fake. The real service turns itself off when the shell API is missing.
        if (demo) s.AddSingleton<IVirtualDesktopService>(_ => new FakeVirtualDesktopService());
        else s.AddSingleton<IVirtualDesktopService>(sp => new WindowsVirtualDesktopService(sp.GetService<ILogger<WindowsVirtualDesktopService>>()));
        s.AddSingleton(sp => new AngryDesktopLock(
            sp.GetRequiredService<AngryPomodoro>(), sp.GetRequiredService<IVirtualDesktopService>(), sp.GetRequiredService<IIslandScheduler>()));
        s.AddSingleton(sp => new PomodoroSchedule(
            sp.GetRequiredService<PomodoroTimer>(), sp.GetRequiredService<AngryPomodoro>(), sp.GetRequiredService<IIslandScheduler>(),
            store: new Island.Windows.Pomodoro.JsonPomodoroScheduleStore(DataFile("pomodoro-schedule.json"))));
        s.AddSingleton(sp => new PomodoroWeeklySchedule(
            sp.GetRequiredService<PomodoroTimer>(), sp.GetRequiredService<AngryPomodoro>(), sp.GetRequiredService<IIslandScheduler>(),
            store: new Island.Windows.Pomodoro.JsonPomodoroWeeklyScheduleStore(DataFile("pomodoro-weekly-schedule.json")),
            reconcileOnCreate: false));
        s.AddSingleton(_ => new Island.Windows.Pomodoro.JsonAngryResumeStore(DataFile("angry-resume.json")));
        // Live Angry state: %LocalAppData%\DynamicIsland\angry-live.json, written every 5 s while a session runs and read
        // by the startup resume and by the guardian (format documented in Island.Windows.Pomodoro.AngryLiveState).
        s.AddSingleton(sp => new Island.Windows.Pomodoro.AngryLiveStateStore(
            path: DataFile("angry-live.json"),
            log: sp.GetService<ILogger<Island.Windows.Pomodoro.AngryLiveStateStore>>()));
        s.AddSingleton(sp => new ForegroundSiteGuard(sp.GetService<ILogger<ForegroundSiteGuard>>()));
        // Mental bridge (Rotina Blindada): does the blocking with loopback HTTP API,
        // live Twitter time tracking and WM_CLOSE window enforcement.
        s.AddSingleton(sp => new MentalStateStore(path: DataFile("mental-state.json"), log: sp.GetService<ILogger<MentalStateStore>>()));
        s.AddSingleton(sp =>
        {
            var store = sp.GetRequiredService<MentalStateStore>();
            var tracker = new MentalTracker(demo ? null : store.Load());
            if (!demo) tracker.Changed += store.SaveDebounced;
            return tracker;
        });
        s.AddSingleton(sp => new MentalBridgeServer(
            sp.GetRequiredService<MentalTracker>(),
            staticRoot: dataDirectory is null ? null : DataFile("rotina-blindada"),
            log: sp.GetService<ILogger<MentalBridgeServer>>(),
            openTwitterUrl: demo ? null : () =>
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://x.com")
                {
                    UseShellExecute = true,
                });
            }));
        s.AddSingleton(sp => new MentalWindowEnforcer(
            sp.GetRequiredService<MentalTracker>(),
            sp.GetRequiredService<IIslandScheduler>(),
            sp.GetService<ILogger<MentalWindowEnforcer>>()));
        // Blocking-extension watchdog: reads every Edge/Chrome profile and mutes + inverts colors while the extension
        // is disabled or missing in any of them. Constructing it reads nothing; App starts it (never in demo), and demo
        // gets an inspector that sees no profiles, no file repair and no persisted state.
        s.AddSingleton(sp =>
        {
            // In tests every file-backed path is redirected to the temporary data directory.
            string extensionDirectory = dataDirectory is null
                ? GuardExtensionFiles.DefaultDirectory
                : DataFile("guard-extension");
            var files = new GuardExtensionFiles(extensionDirectory);
            return new GuardExtensionWatchdogService(
                sp.GetRequiredService<IVolumeService>(),
                sp.GetRequiredService<IColorFilterService>(),
                sp.GetRequiredService<IIslandScheduler>(),
                demo ? () => [] : GuardExtensionWatchdogService.RealInspector(files),
                repairFiles: demo ? null : () => files.Repair(),
                store: demo ? null : new JsonGuardPunishmentStore(
                    DataFile("tampermonkey-watchdog.json"),
                    sp.GetService<ILogger<JsonGuardPunishmentStore>>()),
                log: sp.GetService<ILogger<GuardExtensionWatchdogService>>());
        });
        s.AddSingleton<ClipboardHistory>();
        s.AddSingleton<FileTray>();
        if (demo) s.AddSingleton<IClipboardService, FakeClipboardService>();
        else
        {
            s.AddSingleton<ClipboardReader>();
            s.AddSingleton<IClipboardService>(sp =>
            {
                var settings = sp.GetRequiredService<SettingsHolder>();
                return new WindowsClipboardService(
                    sp.GetService<ILogger<WindowsClipboardService>>(),
                    sp.GetRequiredService<ClipboardReader>().ReadHistory,
                    () => settings.Current.ClipboardEnabled);
            });
        }
        // Performance
        s.AddSingleton<IPerformanceSettingsStore>(_ => new JsonPerformanceSettingsStore(dataDirectory));
        if (demo) s.AddSingleton<IPerformanceSampler, FakePerformanceSampler>();
        else s.AddSingleton<IPerformanceSampler>(_ => new WindowsPerformanceSampler());
        s.AddSingleton(sp => new PerformanceMonitor(
            sp.GetRequiredService<IPerformanceSampler>(), sp.GetRequiredService<IPerformanceSettingsStore>(),
            sp.GetRequiredService<IIslandScheduler>()));


        // Capture: Ctrl+Alt+P print, Ctrl+Alt+R record. Demo mode uses the fake backend, which captures and writes nothing.
        if (demo) s.AddSingleton<IScreenCaptureService, FakeScreenCaptureService>();
        else s.AddSingleton<IScreenCaptureService, WindowsScreenCaptureService>();
        string captureFolder = dataDirectory is null ? CaptureLibrary.DefaultFolder : DataFile("Capturas");
        s.AddSingleton(sp => new CaptureController(
            sp.GetRequiredService<IScreenCaptureService>(), captureFolder,
            notice => sp.GetRequiredService<IslandCoordinator>().Post(new IslandEvent.NoticeRaised(notice)),
            CaptureLibrary.LatestScreenshot(captureFolder)));
        s.AddSingleton(sp => new CaptureHotkeys(
            sp.GetRequiredService<CaptureController>(),
            key => new GlobalHotkey(GlobalHotkey.ModControl | GlobalHotkey.ModAlt, key),
            action => System.Windows.Application.Current.Dispatcher.BeginInvoke(action)));
        s.AddSingleton<ICaptureShortcutStatus>(sp => sp.GetRequiredService<CaptureHotkeys>());

        // Mixer
        if (demo) s.AddSingleton<IAudioMixerService, FakeAudioMixerService>();
        else s.AddSingleton<IAudioMixerService, WindowsAudioMixerService>();

        // Simulated services stay silent: --demo never opens an audio device for the focus sounds.
        s.AddSingleton<Func<IFocusAudioOutput>>(_ => () => demo ? new NullFocusAudioOutput() : new FocusAudioOutput());
        s.AddSingleton<Action<IslandSettings>>(sp => sp.GetRequiredService<SettingsApplier>().Apply);
        // Constructor injection lets ValidateOnBuild check every ShelfContext dependency instead of only the factory lambda.
        s.AddSingleton<ShelfContext>();
        if (demo) s.AddSingleton<IUpdateService, FakeUpdateService>();
        else s.AddSingleton<IUpdateService>(sp => new GitHubUpdateService(
            GitHubUpdateService.CreateHttpClient(), () => sp.GetRequiredService<SettingsHolder>().Current.UpdateRepository,
            GitHubUpdateService.RunningVersion(typeof(ServiceRegistration).Assembly),
            downloadDirectory: dataDirectory is null ? null : DataFile("updates"),
            log: sp.GetService<ILogger<GitHubUpdateService>>(),
            handshake: dataDirectory is null ? null : new Island.Windows.Updates.UpdateHandshake(DataFile("update-state"))));
        // Weather for the idle capsule (Open-Meteo, no key). Demo uses fakes: no network and no file.
        if (demo)
        {
            s.AddSingleton<IWeatherService, FakeWeatherService>();
            s.AddSingleton<IWeatherCache>(_ => new InMemoryWeatherCache());
        }
        else
        {
            s.AddSingleton<IWeatherService>(sp => new OpenMeteoWeatherService(
                OpenMeteoWeatherService.CreateHttpClient(), () => DateTimeOffset.Now, sp.GetService<ILogger<OpenMeteoWeatherService>>()));
            s.AddSingleton<IWeatherCache>(_ => new JsonWeatherCache(dataDirectory));
        }
        s.AddSingleton(sp => new WeatherRefresher(
            sp.GetRequiredService<IWeatherService>(), sp.GetRequiredService<IWeatherCache>(),
            sp.GetRequiredService<IIslandScheduler>(), () => DateTimeOffset.Now));
        // Progress of the SuperPrograma Suite (docs/progress-link.md): the real app listens on the named pipe, demo uses the fake feed.
        if (demo)
        {
            s.AddSingleton<FakeProgressFeed>();
            s.AddSingleton<IProgressFeed>(sp => sp.GetRequiredService<FakeProgressFeed>());
        }
        else s.AddSingleton<IProgressFeed>(sp => new NamedPipeProgressFeed(log: sp.GetService<ILogger<NamedPipeProgressFeed>>()));
        s.AddSingleton(sp => new ProgressTracker(
            sp.GetRequiredService<IProgressFeed>(), sp.GetRequiredService<IIslandScheduler>(), () => DateTimeOffset.Now));
        s.AddSingleton(sp => new ProgressPresenter(
            sp.GetRequiredService<ProgressTracker>(), sp.GetRequiredService<Func<IslandSettings>>()));
        s.AddSingleton<IdlePresenter>();
        s.AddSingleton<IslandCoordinator>();
        s.AddSingleton<IslandViewModel>();
    }
}
