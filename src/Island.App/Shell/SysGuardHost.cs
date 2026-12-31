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
/// Hosts Guardion Connect inside the Dynamic Island process: the agent (when consent was granted), the tray
/// actions and island notices for pairing/transfer events. The old SysGuard network blocking no longer exists;
/// <see cref="LegacySysGuardRemoval"/> erases it from machines that still have it.
/// </summary>
public sealed partial class SysGuardHost : IDisposable
{
    private readonly IslandCoordinator _coordinator;
    private readonly bool _enabled;
    private readonly ClipboardReader? _clipboardReader;
    private readonly object _formsLock = new();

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
    private bool _logInitialized;
    private bool _disposed;

    internal SysGuardHost(IslandCoordinator coordinator, bool enabled, ClipboardReader? clipboardReader)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _enabled = enabled;
        _clipboardReader = clipboardReader;
    }

    /// <summary>Startup path (real runs only): removes what the retired blocker left behind and starts the Connect agent.</summary>
    public Task StartAsync()
    {
        if (!_enabled || _disposed) return Task.CompletedTask;
        InitLog();
        StartConnectAgent();
        return Task.Run(RemoveLegacyBlocker);
    }

    private void RemoveLegacyBlocker()
    {
        if (!LegacySysGuardRemoval.IsPresent()) return;
        Notify("SysGuard", "Removendo o bloqueio antigo. Aceite o pedido de administrador.");
        Notify("SysGuard", LegacySysGuardRemoval.RunElevated() == 0
            ? "Bloqueio antigo removido."
            : "O bloqueio antigo não foi removido. Tentarei na próxima abertura.");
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

    /// <summary>Propagates session lock/suspend and battery state to the hosted Connect agent.</summary>
    public void SetPowerState(bool suspended, bool onBattery)
    {
        if (_disposed) return;
        _agent?.SetPowerState(suspended, onBattery);
    }

    /// <summary>Shows a fused-app notice on the island. Safe to call from agent/background threads.</summary>
    private void Notify(string title, string subtitle)
    {
        if (_disposed) return;
        try { _coordinator.Post(new IslandEvent.NoticeRaised(new Notice(title, subtitle, NoticeGlyphs.Timer))); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* coordenador indo embora */ }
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
