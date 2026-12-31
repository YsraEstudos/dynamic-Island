using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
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
    private bool _sessionLocked;
    private bool _onBattery;

    private static bool IsOnBattery() =>
        System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;

    private void ApplyPowerState()
    {
        if (_services?.GetService<IDisplayService>() is FullscreenDetector detector)
            detector.SetPowerState(_sessionLocked, _onBattery);
        _services?.GetService<GuardExtensionWatchdogService>()?.SetPowerState(_sessionLocked, _onBattery);
        _sysGuard?.SetPowerState(_sessionLocked, _onBattery);
    }

    private void OnDisplayChanged(object? s, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _window?.Nudge();
        _fullscreenRecheck?.Schedule();
    });

    private void OnSessionSwitch(object? s, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _sessionLocked = false;
            _onBattery = IsOnBattery();
            ApplyPowerState();
            Dispatcher.BeginInvoke(() =>
            {
                _window?.Nudge();
                _fullscreenRecheck?.Schedule();
            });
        }
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _sessionLocked = true;
            ApplyPowerState();
            Dispatcher.BeginInvoke(() => _pomodoroContinuity?.Lock());
            StopRecordingFor("a sessão do Windows foi bloqueada");
            // Compact any fragmented LOH pages (e.g. clipboard images) once while the user is away.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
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
        if (e.Mode == PowerModes.StatusChange)
        {
            bool onBattery = IsOnBattery();
            if (onBattery == _onBattery) return;
            _onBattery = onBattery;
            ApplyPowerState();
            return;
        }
        if (e.Mode == PowerModes.Suspend)
        {
            _sessionLocked = true;
            ApplyPowerState();
            StopRecordingFor("o computador entrou em suspensão");
            Dispatcher.Invoke(() => _pomodoroContinuity?.Suspend());
            return;
        }
        if (e.Mode != PowerModes.Resume) return;
        _sessionLocked = false;
        _onBattery = IsOnBattery();
        ApplyPowerState();
        Dispatcher.BeginInvoke(() => _pomodoroContinuity?.Resume());
        Dispatcher.BeginInvoke(() =>
        {
            _window?.Nudge();
            _fullscreenRecheck?.Schedule();
        });
        Dispatcher.BeginInvoke(new Action(() => _services?.GetService<PomodoroWeeklySchedule>()?.RefreshNow()));
    }

    private void OnSystemTimeChanged(object? s, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => _services?.GetService<PomodoroWeeklySchedule>()?.RefreshNow()));

}
