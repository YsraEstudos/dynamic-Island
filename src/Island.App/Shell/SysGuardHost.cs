using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WinForms = System.Windows.Forms;
using WpfMessageBox = System.Windows.MessageBox;
using Island.Core.Application;
using Island.Core.Models;
using SysGuard;
using SysGuard.Connect;
using SysGuardLog = SysGuard.Log;

namespace Island.App.Shell;

/// <summary>
/// Hosts the fused SysGuard inside the Dynamic Island process: the Guardion Connect agent (when consent was
/// granted), the merged tray actions and island notices for pairing/transfer events, plus the legacy service
/// control channel (the old network blocking was retired in favor of Mental/Rotina Blindada). The protection
/// service itself still runs as the SysGuardSvc services (binaries copied to ProgramData by the installer) —
/// it is the same exe, launched with --service.
/// </summary>
public sealed partial class SysGuardHost : IDisposable
{
    private readonly IslandCoordinator _coordinator;
    private readonly bool _enabled;
    private readonly ClipboardReader? _clipboardReader;
    private readonly object _formsLock = new();

    private TrayIconService? _tray;
    private ConnectSettings? _settings;
    private ConnectIdentity? _identity;
    private PeerStore? _peers;
    private ConnectAgent? _agent;
    private WinForms.Form? _devicesForm;
    private Thread? _devicesThread;
    private bool _devicesOpening;
    private List<string>? _pendingDeviceSendPaths;
    private WinForms.Form? _previewForm;
    private Thread? _previewThread;
    private bool _previewOpening;
    private int _refreshing;
    private int _protectionOperationRunning;
    private bool _degradedNotified;
    private bool _vpnNotified;
    private bool _logInitialized;
    private bool _disposed;

    internal SysGuardHost(IslandCoordinator coordinator, bool enabled, ClipboardReader? clipboardReader)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _enabled = enabled;
        _clipboardReader = clipboardReader;
    }

    /// <summary>Wires the merged tray so protection status can be pushed into it.</summary>
    public void AttachTray(TrayIconService tray) => _tray = tray;

    /// <summary>Startup path (real runs only): starts only the Connect agent (SysGuard blocking was retired in favor of Mental/Dynamic Island).</summary>
    public Task StartAsync()
    {
        if (!_enabled || _disposed) return Task.CompletedTask;
        InitLog();
        StartConnectAgent();
        return Task.CompletedTask;
    }

    private void InitLog()
    {
        if (_logInitialized) return;
        _logInitialized = true;
        try { SysGuardLog.Init(Path.Combine(Path.GetTempPath(), "SysGuard.log")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* sem log próprio, a ilha segue */ }
    }

    /// <summary>Starts the Connect agent in-process (only with consent). Failures never block the island.</summary>
    private void StartConnectAgent()
    {
        if (!_enabled || _agent is not null || _disposed) return;
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);
            _settings ??= new ConnectSettings();
            SysGuardLog.Info($"Connect: hospedado pelo Dynamic Island (SysGuard {AppInfo.Version}); {_settings.Describe()}.");

            try
            {
                ConnectStartupCleanup.Run();
                ConnectStartupCleanup.CleanOutgoing(Path.Combine(ConnectPaths.Root, "outgoing"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: limpeza de início falhou: " + ex.Message);
            }

            if (!_settings.HasConsent)
            {
                ConnectLog.Info("Connect: sem consentimento; agente não iniciado.");
                return;
            }

            if (!LoadIdentity(out string? identityError))
            {
                Notify("Guardion Connect", "Não foi possível obter a identidade: " + identityError);
                return;
            }

            _peers ??= new PeerStore();
            _agent = ConnectAgentHost.CreateAgent(_settings, _identity!, _peers,
                _clipboardReader is null ? null : _clipboardReader.ReadConnect);
            _agent.TransferCompleted += OnTransferCompleted;
            _agent.PairingRequested += OnPairingRequested;
            if (!_agent.Start(out string? startError))
            {
                ConnectLog.Warn("Connect: agente hospedado não iniciou: " + startError);
                Notify("Guardion Connect", "O agente não iniciou: " + startError);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Starting hosted SysGuard Connect agent failed");
            try { ConnectLog.Error("Connect: falha ao iniciar o agente hospedado.", ex); }
            catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { /* log do Connect indisponível */ }
        }
    }

    private bool LoadIdentity(out string? error)
    {
        error = null;
        if (_identity is not null) return true;
        var store = new IdentityStore();
        _identity = store.LoadOrCreate(out bool created, out error);
        if (_identity is null) return false;
        if (created) ConnectLog.Info("Connect: identidade criada em " + store.Directory + ".");
        if (error is not null) ConnectLog.Info("Connect: aviso de identidade: " + error);
        return true;
    }

    private void OnTransferCompleted(TransferResult result)
    {
        string name = result.FileName ?? (result.LocalPath is not null ? Path.GetFileName(result.LocalPath) : "arquivo");
        if (result.Ok)
        {
            Notify("Arquivo recebido", name);
        }
        else if (result.Outcome != TransferOutcome.Canceled)
        {
            Notify("Transferência falhou", result.Error ?? name);
        }
    }

    private void OnPairingRequested(PairingAttempt attempt)
    {
        // Só avisa: quem confirma/recusa é a janela de Dispositivos (assinatura própria do agente).
        Notify("Pedido de pareamento", $"{attempt.PeerName} — código {attempt.SasDisplay}");
        ConnectLog.Info($"Connect: pedido de pareamento de '{attempt.PeerName}' (código {attempt.SasDisplay}).");
    }

    /// <summary>Opens (or reuses) the Guardion Connect Devices window on its own WinForms STA thread.</summary>
    public void OpenDevices(IReadOnlyList<string>? initialSendPaths = null)
    {
        if (_disposed) return;
        InitLog();
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);
            lock (_formsLock)
            {
                if (_devicesForm is { IsDisposed: false } existing)
                {
                    existing.BeginInvoke(new Action(() =>
                    {
                        // Janela já aberta: os itens entram na fila dela em vez de abrir outra.
                        if (initialSendPaths is { Count: > 0 })
                            (existing as DevicesForm)?.QueueSendPaths(initialSendPaths);
                        if (existing.WindowState == WinForms.FormWindowState.Minimized)
                            existing.WindowState = WinForms.FormWindowState.Normal;
                        existing.Activate();
                    }));
                    return;
                }

                if (_devicesOpening)
                {
                    // Outra chamada já está criando a janela: guarda os caminhos para a janela em abertura em vez
                    // de abrir uma segunda instância disputando o mesmo PeerStore.
                    if (initialSendPaths is { Count: > 0 })
                        (_pendingDeviceSendPaths ??= new List<string>()).AddRange(initialSendPaths);
                    return;
                }

                if (_disposed) return;
                _devicesOpening = true;
            }

            try
            {
                _settings ??= new ConnectSettings();
                if (!LoadIdentity(out string? identityError))
                {
                    lock (_formsLock) _devicesOpening = false;
                    WpfMessageBox.Show("Não foi possível obter a identidade do Guardion Connect.\n\n" + identityError,
                        "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _peers ??= new PeerStore();
                var settings = _settings;
                var identity = _identity!;
                var peers = _peers;
                var agent = _agent;
                var thread = new Thread(() => RunDevicesForm(settings, identity, peers, agent, initialSendPaths))
                {
                    IsBackground = true,
                    Name = "SysGuard.Devices",
                };
                thread.SetApartmentState(ApartmentState.STA);
                lock (_formsLock)
                {
                    if (_disposed)
                    {
                        _devicesOpening = false;
                        return;
                    }
                    _devicesThread = thread;
                }
                thread.Start();
            }
            catch
            {
                lock (_formsLock) _devicesOpening = false;
                throw;
            }
        }
        catch (Exception ex)
        {
            lock (_formsLock) _devicesOpening = false;
            Serilog.Log.Error(ex, "Opening Guardion Connect devices window failed");
            WpfMessageBox.Show("Não foi possível abrir a janela de Dispositivos.\n\n" + ex.Message,
                "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RunDevicesForm(ConnectSettings settings, ConnectIdentity identity, PeerStore peers, ConnectAgent? agent,
        IReadOnlyList<string>? initialSendPaths = null)
    {
        WinForms.Form? form = null;
        try
        {
            IReadOnlyList<string>? pendingPaths;
            lock (_formsLock)
            {
                pendingPaths = _pendingDeviceSendPaths;
                _pendingDeviceSendPaths = null;
            }
            form = new DevicesForm(settings, identity, peers, null, agent, CombinePaths(initialSendPaths, pendingPaths));
            bool disposedNow;
            lock (_formsLock)
            {
                disposedNow = _disposed;
                _devicesOpening = false;
                if (!disposedNow) _devicesForm = form;
            }
            if (disposedNow)
            {
                form.Dispose();
                return;
            }
            form.FormClosed += (_, _) =>
            {
                lock (_formsLock)
                {
                    if (ReferenceEquals(_devicesForm, form)) _devicesForm = null;
                    _devicesThread = null;
                }
            };
            WinForms.Application.Run(form);
        }
        catch (Exception ex)
        {
            lock (_formsLock)
            {
                if (ReferenceEquals(_devicesForm, form)) _devicesForm = null;
                if (_devicesForm is null) _devicesOpening = false;
                _devicesThread = null;
            }
            ConnectLog.Error("Connect: falha ao abrir Dispositivos hospedado.", ex);
        }
        finally
        {
            lock (_formsLock)
            {
                if (form is not null && ReferenceEquals(_devicesForm, form)) _devicesForm = null;
            }
        }
    }

    /// <summary>Opens (or reuses) the Connect discovery preview on its own WinForms STA thread.</summary>
    public void OpenPreview()
    {
        if (_disposed) return;
        InitLog();
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);
            lock (_formsLock)
            {
                if (_previewForm is { IsDisposed: false } existing)
                {
                    existing.BeginInvoke(new Action(existing.Activate));
                    return;
                }
                if (_previewOpening) return;
                if (_disposed) return;
                _previewOpening = true;
            }

            try
            {
                _settings ??= new ConnectSettings();
                var settings = _settings;
                var thread = new Thread(() => RunPreviewForm(settings))
                {
                    IsBackground = true,
                    Name = "SysGuard.Preview",
                };
                thread.SetApartmentState(ApartmentState.STA);
                lock (_formsLock)
                {
                    if (_disposed)
                    {
                        _previewOpening = false;
                        return;
                    }
                    _previewThread = thread;
                }
                thread.Start();
            }
            catch
            {
                lock (_formsLock) _previewOpening = false;
                throw;
            }
        }
        catch (Exception ex)
        {
            lock (_formsLock) _previewOpening = false;
            Serilog.Log.Error(ex, "Opening Guardion Connect preview failed");
            WpfMessageBox.Show("Não foi possível abrir a prévia do Guardion Connect.\n\n" + ex.Message,
                "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RunPreviewForm(ConnectSettings settings)
    {
        WinForms.Form? form = null;
        try
        {
            form = new DiscoveryPreviewForm(settings);
            bool disposedNow;
            lock (_formsLock)
            {
                disposedNow = _disposed;
                _previewOpening = false;
                if (!disposedNow) _previewForm = form;
            }
            if (disposedNow)
            {
                form.Dispose();
                return;
            }
            form.FormClosed += (_, _) =>
            {
                lock (_formsLock)
                {
                    if (ReferenceEquals(_previewForm, form)) _previewForm = null;
                    _previewThread = null;
                }
            };
            WinForms.Application.Run(form);
        }
        catch (Exception ex)
        {
            lock (_formsLock)
            {
                if (ReferenceEquals(_previewForm, form)) _previewForm = null;
                if (_previewForm is null) _previewOpening = false;
                _previewThread = null;
            }
            ConnectLog.Error("Connect: falha ao abrir a prévia hospedada.", ex);
        }
        finally
        {
            lock (_formsLock)
            {
                if (form is not null && ReferenceEquals(_previewForm, form)) _previewForm = null;
            }
        }
    }

    private static IReadOnlyList<string>? CombinePaths(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        if (second is not { Count: > 0 }) return first;
        if (first is not { Count: > 0 }) return second;
        var combined = new List<string>(first.Count + second.Count);
        combined.AddRange(first);
        combined.AddRange(second);
        return combined;
    }

    /// <summary>Runs the Connect doctor off the UI thread (writes/opens its report like the standalone mode).</summary>
    public void OpenDoctor()
    {
        if (_disposed) return;
        InitLog();
        _ = Task.Run(() =>
        {
            try { ConnectDoctorHost.Run([ "--connect-doctor" ]); }
            catch (Exception ex) { Serilog.Log.Error(ex, "Connect doctor failed"); }
        });
    }

    /// <summary>Refreshes the protection status line in the tray (called when the menu opens).</summary>
    public void RefreshProtectionStatus()
    {
        if (!_enabled || _disposed) return;
        _ = RefreshProtectionStatusAsync();
    }

    private async Task RefreshProtectionStatusAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            string response;
            try
            {
                response = await Task.Run(() => PipeClient.Send("STATUS", 2500));
            }
            catch (Exception ex)
            {
                SysGuardLog.Error("Falha ao consultar o serviço.", ex);
                response = "ERR UNAVAILABLE";
            }

            ApplyStatus(response);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private void ApplyStatus(string response)
    {
        if (response == "ERR BUSY")
        {
            _tray?.SetProtectionStatus("Proteção do SysGuard: operação em andamento");
            _tray?.SetProtectionActions(string.Empty, available: false, busy: true, canRepair: false);
            return;
        }

        bool vpn = response.Contains(" VPN", StringComparison.Ordinal);
        bool available;
        bool prot = false;
        bool degraded = false;
        if (response.StartsWith("OK PROTECTED DEGRADED", StringComparison.Ordinal))
        {
            available = true;
            prot = true;
            degraded = true;
        }
        else if (response.StartsWith("OK PROTECTED", StringComparison.Ordinal))
        {
            available = true;
            prot = true;
        }
        else if (response.StartsWith("OK UNPROTECTED", StringComparison.Ordinal))
        {
            available = true;
        }
        else
        {
            available = false;
        }

        if (degraded && !_degradedNotified)
        {
            _degradedNotified = true;
            Notify("SysGuard", "Proteção ativa, mas uma camada não pôde ser aplicada. Abra o menu e verifique.");
        }
        if (!degraded) _degradedNotified = false;

        if (prot && vpn && !_vpnNotified)
        {
            _vpnNotified = true;
            Notify("SysGuard", "VPN/túnel ativo neste computador: o filtro de DNS pode não valer para o tráfego dela.");
        }
        else if (!vpn)
        {
            _vpnNotified = false;
        }

        if (!available)
        {
            _tray?.SetProtectionStatus("SysGuard: desativado (bloqueio agora via Mental/Dynamic Island)");
            _tray?.SetProtectionActions(string.Empty, available: false, canRepair: false);
            return;
        }

        if (!prot)
        {
            // Service answers but blocking is retired: there is nothing to toggle or repair; uninstall stays available.
            _tray?.SetProtectionStatus("SysGuard: bloqueio desativado (Mental/Dynamic Island)");
            _tray?.SetProtectionActions(string.Empty, available: true, canToggle: false, canRepair: false);
            return;
        }

        string statusText = degraded
            ? "Proteção legada do SysGuard: ativa (parcial)"
            : vpn ? "Proteção legada do SysGuard: ativa — VPN ativa" : "Proteção legada do SysGuard: ativa (use Desinstalar)";
        _tray?.SetProtectionStatus(statusText);
        _tray?.SetProtectionActions("Desativar proteção do SysGuard...", available: true, degraded: degraded);
    }

    /// <summary>Lock/unlock the protection (password prompt on the UI thread, pipe call off it).</summary>
    public void ToggleProtection() => _ = RunProtectionOperationAsync(ToggleProtectionAsync);

    private async Task ToggleProtectionAsync()
    {
        if (_disposed) return;
        InitLog();
        string status = await Task.Run(() => PipeClient.Send("STATUS", 2500));
        if (status == "ERR BUSY")
        {
            HandleResponse(status, null);
            RefreshProtectionStatus();
            return;
        }

        bool available = status.StartsWith("OK", StringComparison.Ordinal);
        if (!available)
        {
            Notify("SysGuard", "Serviço de proteção indisponível.");
            RefreshProtectionStatus();
            return;
        }

        bool prot = status.StartsWith("OK PROTECTED", StringComparison.Ordinal);
        string response;
        if (prot)
        {
            var password = PasswordDialog.AskPassword(null, AppInfo.AppName, "Digite a senha para desativar a proteção:");
            if (password is null) return;
            response = await Task.Run(() => PipeClient.SendEncoded("UNLOCK", PipeClient.ProtectionOperationTimeoutMs, password));
            HandleResponse(response, "Proteção desativada.", "Proteção desativada. O arquivo hosts está travado por outro programa (antivírus?) e será liberado assim que possível.");
        }
        else
        {
            response = await Task.Run(() => PipeClient.Send("LOCK", PipeClient.ProtectionOperationTimeoutMs));
            HandleResponse(response, "Proteção ativada.", "Proteção parcial. O SysGuard vai tentar reaplicar a camada pendente.");
        }

        RefreshProtectionStatus();
    }

    /// <summary>Changes the protection password (prompts on the UI thread, pipe call off it).</summary>
    public void ChangePassword() => _ = ChangePasswordAsync();

    private async Task ChangePasswordAsync()
    {
        if (_disposed) return;
        InitLog();
        string status = await Task.Run(() => PipeClient.Send("STATUS", 2500));
        if (!status.StartsWith("OK", StringComparison.Ordinal)) return;

        var current = PasswordDialog.AskPassword(null, AppInfo.AppName, "Digite a senha atual:");
        if (current is null) return;
        var next = PasswordDialog.AskNewPassword(null, AppInfo.AppName, "Crie a nova senha:");
        if (next is null) return;

        string response = await Task.Run(() => PipeClient.SendEncoded("CHANGE", 8000, current, next));
        HandleResponse(response, "Senha alterada.");
    }

    /// <summary>Removes the protection via the service. The island keeps running; only the SysGuard component goes away.</summary>
    public void UninstallProtection() => _ = RunProtectionOperationAsync(UninstallProtectionAsync);

    private async Task UninstallProtectionAsync()
    {
        if (_disposed) return;
        InitLog();

        if (WpfMessageBox.Show(
                "Remover a proteção e desinstalar o SysGuard deste computador?",
                "Dynamic Island", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        var password = PasswordDialog.AskPassword(null, AppInfo.AppName, "Digite a senha para desinstalar:");
        if (password is null) return;

        int code = await Task.Run(() => InstallFlow.RunForceUninstallElevated(password));
        if (code == 0)
        {
            Notify("SysGuard", "Proteção removida. O serviço será encerrado e a pasta de instalação será apagada. O computador pode ser reiniciado para concluir.");
        }
        else if (code == ForceUninstallGate.InvalidPasswordExitCode)
        {
            Notify("SysGuard", "Senha incorreta.");
        }
        else if (code != InstallFlow.Canceled)
        {
            Notify("SysGuard", "Não foi possível remover a proteção. Veja os logs do SysGuard.");
        }
        RefreshProtectionStatus();
    }

    /// <summary>Runs the elevated repair/setup off the UI thread.</summary>
    public void RepairProtection() => _ = RunProtectionOperationAsync(RepairProtectionAsync);

    private async Task RepairProtectionAsync()
    {
        if (_disposed) return;
        InitLog();
        string status = await Task.Run(() => PipeClient.Send("STATUS", 2500));
        if (status == "ERR BUSY")
        {
            Notify("SysGuard", "Aguarde a operação de proteção em andamento.");
            return;
        }
        if (status.StartsWith("OK PROTECTED DEGRADED", StringComparison.Ordinal))
        {
            string response = await Task.Run(() => PipeClient.Send("LOCK", PipeClient.ProtectionOperationTimeoutMs));
            HandleResponse(response, "Proteção ativada.", "Proteção parcial. Veja os logs do SysGuard.");
            RefreshProtectionStatus();
            return;
        }

        int code = await Task.Run(() => InstallFlow.RunSetupElevated(repair: true));
        if (code == 0)
        {
            Notify("SysGuard", "Instalação reparada.");
        }
        else if (code != InstallFlow.Canceled)
        {
            Notify("SysGuard", "Não foi possível reparar a instalação.");
        }

        RefreshProtectionStatus();
    }

    private async Task RunProtectionOperationAsync(Func<Task> operation)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _protectionOperationRunning, 1) != 0)
        {
            Notify("SysGuard", "Aguarde a operação de proteção em andamento.");
            return;
        }

        try { await operation(); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Falha na operação de proteção do SysGuard");
            Notify("SysGuard", "Não foi possível concluir a operação de proteção.");
        }
        finally { Interlocked.Exchange(ref _protectionOperationRunning, 0); }
    }

    /// <summary>Shows a fused-app notice on the island. Safe to call from agent/background threads.</summary>
    private void Notify(string title, string subtitle)
    {
        if (_disposed) return;
        try { _coordinator.Post(new IslandEvent.NoticeRaised(new Notice(title, subtitle, NoticeGlyphs.Timer))); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* coordenador indo embora */ }
    }

    /// <summary>Old tray's response handling, with balloon tips replaced by island notices.</summary>
    private bool HandleResponse(string response, string? successMessage, string? partialMessage = null)
    {
        if (response is "OK" or "OK PARTIAL")
        {
            if (response == "OK PARTIAL")
                Notify("SysGuard", partialMessage ?? "Operação concluída parcialmente.");
            else if (successMessage is not null)
                Notify("SysGuard", successMessage);
            return true;
        }

        if (response.StartsWith("ERR AUTH", StringComparison.Ordinal))
        {
            int remaining = ParseTrailingInt(response);
            Notify("SysGuard", remaining > 0
                ? $"Senha incorreta. Tentativas restantes: {remaining}."
                : "Senha incorreta. Aguarde para tentar de novo.");
            return false;
        }

        if (response.StartsWith("ERR LOCKOUT", StringComparison.Ordinal))
        {
            int seconds = Math.Max(1, ParseTrailingInt(response));
            Notify("SysGuard", $"Muitas tentativas. Aguarde {seconds} segundos.");
            return false;
        }

        if (response.StartsWith("ERR WEAK", StringComparison.Ordinal))
        {
            Notify("SysGuard", "A nova senha precisa ter pelo menos 6 caracteres.");
            return false;
        }

        if (response.StartsWith("ERR UNAVAILABLE", StringComparison.Ordinal))
        {
            Notify("SysGuard", "Serviço de proteção indisponível.");
            RefreshProtectionStatus();
            return false;
        }

        if (response == "ERR BUSY")
        {
            Notify("SysGuard", "Aguarde a operação de proteção em andamento.");
            return false;
        }

        if (response == "ERR RESTORE PARTIAL")
        {
            Notify("SysGuard", "A desativação falhou e a proteção ficou parcial. Verifique o status e os logs.");
            return false;
        }

        if (response.StartsWith("ERR RESTORE", StringComparison.Ordinal))
        {
            Notify("SysGuard", "Não foi possível restaurar o sistema; a proteção foi mantida.");
            RefreshProtectionStatus();
            return false;
        }

        if (response.StartsWith("ERR CLEANUP", StringComparison.Ordinal))
        {
            Notify("SysGuard", "Sistema restaurado, mas a limpeza não pôde ser agendada. Reinicie e tente desinstalar de novo.");
            return false;
        }

        if (response.StartsWith("ERR TIMEOUT", StringComparison.Ordinal))
        {
            Notify("SysGuard", "O serviço demorou para responder. Verifique o status no menu.");
            RefreshProtectionStatus();
            return false;
        }

        Notify("SysGuard", "Não foi possível concluir a operação.");
        return false;
    }

    private static int ParseTrailingInt(string response)
    {
        var space = response.LastIndexOf(' ');
        return space >= 0 && int.TryParse(response[(space + 1)..], out int value) ? value : 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_agent is not null)
            {
                _agent.TransferCompleted -= OnTransferCompleted;
                _agent.PairingRequested -= OnPairingRequested;
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { /* agente já encerrado */ }

        lock (_formsLock)
        {
            CloseForm(_devicesForm);
            CloseForm(_previewForm);
            _devicesForm = null;
            _previewForm = null;
        }

        _agent?.Dispose();
        _agent = null;
        _identity?.Dispose();
        _identity = null;
    }

    private static void CloseForm(WinForms.Form? form)
    {
        if (form is null || form.IsDisposed) return;
        try { form.BeginInvoke(new Action(form.Close)); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* janela já fechando */ }
    }
}
