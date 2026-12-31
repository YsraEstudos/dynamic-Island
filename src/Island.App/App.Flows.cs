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
            ? new Notice("Atualização desfeita", $"{outcome.Tag} não abriu; a versão anterior voltou.", NoticeGlyphs.Timer, Urgent: true)
            : new Notice("Atualização não instalada", $"{outcome.Tag} não foi copiada; nada mudou.", NoticeGlyphs.Timer, Urgent: true)));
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
                NoticeGlyphs.Timer,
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
            ShutdownIsland();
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

    /// <summary>
    /// Internal shutdown: lets the island window close (it refuses every user-facing close) and stops the application.
    /// Used by update install, handoff, smoke/soak runs and OS session end.
    /// </summary>
    private void ShutdownIsland(int exitCode = 0)
    {
        _keepAlive?.StopForExit();
        _window?.AllowCloseForShutdown();
        Shutdown(exitCode);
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
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Procurando atualizações", "Atualização", NoticeGlyphs.Timer)));
            try
            {
                update = await updates.CheckAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Update check failed");
                coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Falha na atualização", "Veja os logs", NoticeGlyphs.Timer)));
                return;
            }
            if (update is null)
            {
                coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Atualização", "Você já está na versão mais recente.", NoticeGlyphs.Timer)));
                return;
            }
        }
        if (_quitRequestInProgress) return;
        _quitRequestInProgress = true;
        bool launched = false;
        try
        {
            coordinator.Post(new IslandEvent.NoticeRaised(new Notice($"Baixando {update.Tag}", "Atualização", NoticeGlyphs.Timer)));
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
                ShutdownIsland(); // No awaits or fallible notifications after the helper has started.
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Installing update {Tag} failed", update.Tag);
            if (!launched) coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Falha na atualização", "Veja os logs", NoticeGlyphs.Timer)));
        }
        finally
        {
            if (!launched)
            {
                // The update did not happen: put the guard back on this still-running session.
                _services?.GetService<CaptureController>()?.CancelHandoffPreparation();
                _liveState?.EnsureGuardian();
                _keepAlive?.Resume();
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
        _keepAlive?.StopForExit();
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
            if (await FlushQuickNotesBeforeShutdownAsync()) ShutdownIsland();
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
            return update is null ? "Você já está na versão mais recente." : $"{update.Tag} está disponível. Clique com o botão direito na ilha e escolha Instalar atualização.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Update check failed");
            return "Não foi possível verificar atualizações. Tente de novo mais tarde.";
        }
    }

    /// <summary>"Check for updates" from the island menu: the outcome is a temporary notice.</summary>
    private static async Task CheckUpdatesFromMenuAsync(IUpdateService updates, IslandCoordinator coordinator)
    {
        coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Procurando atualizações", "Atualização", NoticeGlyphs.Timer)));
        string result = await CheckForUpdatesAsync(updates);
        coordinator.Post(new IslandEvent.NoticeRaised(new Notice("Atualização", result, NoticeGlyphs.Timer)));
    }

    /// <summary>True when no Angry session is active, or when its phrase was entered during a locked focus.</summary>
    private bool ConfirmNotLocked() => _angry is not { IsSessionActive: true } || UnlockWindow.ShowFor(_angry);

    private void OpenSettings(SettingsHolder holder, SettingsApplier applier, MonitorService monitors)
    {
        if (_settingsWindow is null)
        {
            var names = monitors.GetMonitors()
                .Select(m => $"Monitor {m.Index + 1}{(m.IsPrimary ? " (principal)" : "")} - {m.Width}x{m.Height}")
                .ToList();
            var phone = _services!.GetRequiredService<IPhoneBlockNotifier>();
            var updates = _services!.GetRequiredService<IUpdateService>();
            var svm = new SettingsViewModel(holder.Current, names, applier.Apply, (span, token) => phone.NotifyAsync(span, token),
                () => CheckForUpdatesAsync(updates), () => holder.Current,
                _services!.GetRequiredService<PomodoroSoundPlayer>().Play,
                securityLocked: () => _angry?.IsSessionActive == true,
                // Turning the phone block off outside a session needs a typed phrase (PC-02): one click is not enough.
                confirmSecurityChange: () => SecurityConfirmWindow.Confirm(_settingsWindow, "desligar o bloqueio do celular"),
                monitors: monitors.GetMonitors());
            _settingsWindow = new SettingsWindow(svm);
            // Closing really closes it, so its visual tree is freed instead of sitting hidden for the app's lifetime.
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.ShowOrActivate();
    }

    private async Task InitializeQuickNotesAsync(QuickNotesService quickNotes)
    {
        try { await quickNotes.InitializeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Log.Error(ex, "Quick notes failed to initialize"); }
    }

    private async Task InitializeGameNotesAsync(GameNotesService gameNotes)
    {
        try { await gameNotes.InitializeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Log.Error(ex, "Game notes failed to initialize"); }
    }

    private void ApplyFullscreenRecheck(bool _)
    {
        // Evaluate raised FullscreenChanged when the state differed; the coordinator turns it into Suspended through
        // the view model. Re-assert topmost/position after that queued UI update, unless the island is hidden.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_window is null) return;
            if (_services?.GetService<IslandCoordinator>()?.State.Suspended == true) return;
            _window.Nudge();
        }));
    }

}
