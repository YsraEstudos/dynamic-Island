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
        _fullscreenRecheck?.Dispose();
        _pomodoroContinuity?.Dispose();
        _soak?.Dispose();
        _liveState?.Dispose();
        _keepAlive?.Dispose();
        _phoneBlock?.Dispose();
        _settingsTamperWatch?.Dispose();
        _hotkey?.Dispose();
        _quickNotesHotkey?.Dispose();
        _sysGuard?.Dispose();
        _tray?.Dispose();
        _quickNotesWindowManager?.CloseForShutdown();
        _settingsWindow?.CloseForShutdown();
        _window?.CloseForShutdown();
        _services?.Dispose();
        _guard?.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
