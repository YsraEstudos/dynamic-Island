using System.Drawing;
using System.Windows.Forms;
using SysGuard.Connect;

namespace SysGuard;

/// <summary>
/// Processo da bandeja: ícone na área de notificação (por padrão, nos ícones ocultos), menu mínimo,
/// proteção da janela ativa e comunicação com o serviço. Não tem janela principal.
/// </summary>
internal sealed class TrayApplication : ApplicationContext
{
    private readonly Icon _icon;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _changeItem;
    private readonly ToolStripMenuItem _uninstallItem;
    private readonly ToolStripMenuItem _repairItem;
    private readonly ToolStripMenuItem _connectItem;
    private readonly ToolStripMenuItem _devicesItem;
    private readonly WindowGuard _windowGuard;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private DiscoveryPreviewForm? _connectForm;
    private DevicesForm? _devicesForm;
    private int _refreshing;
    private bool _togglePending;
    private bool _serviceBusy;
    private bool _available;
    private bool _protected = true;
    private bool _degraded;
    private bool _degradedNotified;
    private bool _vpn;
    private bool _vpnNotified;

    public TrayApplication()
    {
        // Migração da 1.1: limpa o modo restrito do YouTube que a 1.0 gravava, inclusive no HKCU do
        // usuário (o serviço SYSTEM já faz HKLM/HKU; aqui garante o perfil da bandeja).
        LegacyPolicies.RemoveAll();

        _statusItem = new ToolStripMenuItem("Verificando...") { Enabled = false };
        _toggleItem = new ToolStripMenuItem("Desativar proteção...");
        _changeItem = new ToolStripMenuItem("Alterar senha...");
        _uninstallItem = new ToolStripMenuItem("Desinstalar...");
        _repairItem = new ToolStripMenuItem("Reparar instalação (administrador)...") { Visible = false };
        _connectItem = new ToolStripMenuItem("Guardion Connect (prévia)...");
        _devicesItem = new ToolStripMenuItem("Guardion Connect — Dispositivos...");

        _toggleItem.Click += async (_, _) => await ToggleProtectionAsync();
        _changeItem.Click += (_, _) => ChangePassword();
        _uninstallItem.Click += (_, _) => Uninstall();
        _repairItem.Click += (_, _) => Repair();
        _connectItem.Click += (_, _) => OpenConnectPreview();
        _devicesItem.Click += (_, _) => OpenConnectDevices();

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(_changeItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_uninstallItem);
        _menu.Items.Add(_repairItem);
        // O Connect não depende de _available: fica visível mesmo com o serviço de proteção fora.
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_devicesItem);
        _menu.Items.Add(_connectItem);
        _menu.Opening += (_, _) => RefreshStatusAsync();

        _icon = TrayIconFactory.Create();
        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = AppInfo.AppName,
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _menu.Show(Cursor.Position);
        };
        _notifyIcon.DoubleClick += (_, _) => _menu.Show(Cursor.Position);

        _windowGuard = new WindowGuard(() => _available && _protected);
        _windowGuard.Start();

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _refreshTimer.Tick += (_, _) => RefreshStatusAsync();
        _refreshTimer.Start();

        RefreshStatusAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Dispose();
            _windowGuard.Dispose();
            _connectForm?.Dispose();
            _connectForm = null;
            _devicesForm?.Dispose();
            _devicesForm = null;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _icon.Dispose();
        }

        base.Dispose(disposing);
    }

    private async void RefreshStatusAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            string response = await Task.Run(() => PipeClient.Send("STATUS", 2500));
            ApplyStatus(response);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao consultar o serviço.", ex);
            ApplyStatus("ERR UNAVAILABLE");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private void ApplyStatus(string response)
    {
        _serviceBusy = response == "ERR BUSY";
        if (_serviceBusy)
        {
            UpdateMenu();
            return;
        }

        bool vpn = response.Contains(" VPN", StringComparison.Ordinal);
        if (response.StartsWith("OK PROTECTED DEGRADED", StringComparison.Ordinal))
        {
            _available = true;
            _protected = true;
            _degraded = true;
            _vpn = vpn;
        }
        else if (response.StartsWith("OK PROTECTED", StringComparison.Ordinal))
        {
            _available = true;
            _protected = true;
            _degraded = false;
            _degradedNotified = false;
            _vpn = vpn;
        }
        else if (response.StartsWith("OK UNPROTECTED", StringComparison.Ordinal))
        {
            _available = true;
            _protected = false;
            _degraded = false;
            _degradedNotified = false;
            _vpn = false;
        }
        else
        {
            _available = false;
            _vpn = false;
        }

        if (_degraded && !_degradedNotified)
        {
            _degradedNotified = true;
            Notify("Proteção ativa, mas uma camada não pôde ser aplicada. Abra o menu e verifique.");
        }

        if (_vpn && !_vpnNotified)
        {
            _vpnNotified = true;
            Notify("VPN/túnel ativo neste computador: o filtro de DNS pode não valer para o tráfego dela.");
        }
        else if (!_vpn)
        {
            _vpnNotified = false;
        }

        UpdateMenu();
    }

    private void UpdateMenu()
    {
        if (_togglePending || _serviceBusy)
        {
            _statusItem.Text = "Operação de proteção em andamento";
            _toggleItem.Visible = false;
            _changeItem.Visible = false;
            _uninstallItem.Visible = false;
            _repairItem.Visible = false;
            return;
        }

        if (!_available)
        {
            _statusItem.Text = "Serviço indisponível";
            _toggleItem.Visible = false;
            _changeItem.Visible = false;
            _uninstallItem.Visible = false;
            _repairItem.Visible = true;
            return;
        }

        _statusItem.Text = _protected
            ? (_degraded
                ? "Proteção ativa (parcial)"
                : _vpn ? "Proteção ativa — VPN ativa (DNS pode escapar)" : "Proteção ativa")
            : "Proteção desativada";
        _toggleItem.Text = _protected ? "Desativar proteção..." : "Ativar proteção";
        _toggleItem.Visible = true;
        _changeItem.Visible = true;
        _uninstallItem.Visible = true;
        _repairItem.Visible = false;
    }

    private async Task ToggleProtectionAsync()
    {
        if (!_available || _serviceBusy || _togglePending) return;

        bool disable = _protected;
        _togglePending = true;
        UpdateMenu();
        try
        {
            if (disable)
            {
                var password = PasswordDialog.AskPassword(null, AppInfo.AppName, "Digite a senha para desativar a proteção:");
                if (password is null) return;

                string response = await Task.Run(() => PipeClient.SendEncoded("UNLOCK", PipeClient.ProtectionOperationTimeoutMs, password));
                HandleResponse(response, "Proteção desativada.", "Proteção desativada. O arquivo hosts está travado por outro programa (antivírus?) e será liberado assim que possível.");
            }
            else
            {
                string response = await Task.Run(() => PipeClient.Send("LOCK", PipeClient.ProtectionOperationTimeoutMs));
                HandleResponse(response, "Proteção ativada.", "Proteção parcial. O serviço tentará reaplicar a camada pendente.");
            }
        }
        finally
        {
            _togglePending = false;
            UpdateMenu();
            RefreshStatusAsync();
        }
    }

    private void ChangePassword()
    {
        if (!_available) return;

        var current = PasswordDialog.AskPassword(null, AppInfo.AppName, "Digite a senha atual:");
        if (current is null) return;

        var next = PasswordDialog.AskNewPassword(null, AppInfo.AppName, "Crie a nova senha:");
        if (next is null) return;

        string response = PipeClient.SendEncoded("CHANGE", 8000, current, next);
        if (response == "OK")
        {
            Notify("Senha alterada.");
            return;
        }

        HandleResponse(response, null);
    }

    private void Uninstall()
    {
        if (!_available) return;

        var confirm = MessageBox.Show(
            "Remover a proteção e desinstalar o SysGuard deste computador?",
            AppInfo.AppName,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        var password = PasswordDialog.AskPassword(
            null, AppInfo.AppName, "Digite a senha para desinstalar:");
        if (password is null) return;

        string response = PipeClient.SendEncoded("UNINSTALL", 180000, password);
        if (response != "OK")
        {
            HandleResponse(response, null);
            return;
        }

        _notifyIcon.Visible = false;
        MessageBox.Show(
            "Proteção removida. O serviço será encerrado e a pasta de instalação será apagada. " +
            "O computador pode ser reiniciado para concluir.",
            AppInfo.AppName,
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        ExitThread();
    }

    private void Repair()
    {
        int code = InstallFlow.RunSetupElevated(repair: true);
        if (code == 0)
        {
            RefreshStatusAsync();
            return;
        }

        if (code != InstallFlow.Canceled)
            MessageBox.Show("Não foi possível reparar a instalação.", AppInfo.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    /// <summary>
    /// Abre a janela de Dispositivos do Guardion Connect (agente + pareamento). A identidade é carregada
    /// sob demanda e descartada quando a janela fecha; nada disso passa pelo serviço de proteção.
    /// </summary>
    private void OpenConnectDevices()
    {
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);

            if (_devicesForm is { IsDisposed: false })
            {
                _devicesForm.Activate();
                return;
            }

            var store = new IdentityStore();
            var identity = store.LoadOrCreate(out bool created, out var identityError);
            if (identity is null)
            {
                MessageBox.Show(
                    "Não foi possível obter a identidade do Guardion Connect.\n\n" + identityError,
                    AppInfo.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (created) ConnectLog.Info("Connect: identidade criada em " + store.Directory + ".");

            var form = new DevicesForm(new ConnectSettings(), identity, new PeerStore());
            form.FormClosed += (_, _) =>
            {
                _devicesForm = null;
                identity.Dispose();
                form.Dispose();
            };
            _devicesForm = form;
            form.Show();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao abrir a janela de Dispositivos do Guardion Connect.", ex);
            MessageBox.Show(
                "Não foi possível abrir a janela de Dispositivos.\n\n" + ex.Message,
                AppInfo.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// Abre a prévia do Guardion Connect. Não passa por <see cref="PipeClient"/> nem por
    /// <see cref="_available"/>: a descoberta é independente do estado da proteção e o item do menu
    /// continua visível com o serviço fora. Nada da descoberta entra no timer de 5 s.
    /// </summary>
    private void OpenConnectPreview()
    {
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);

            if (_connectForm is { IsDisposed: false })
            {
                _connectForm.Activate();
                return;
            }

            var form = new DiscoveryPreviewForm(new ConnectSettings());
            form.FormClosed += (_, _) =>
            {
                _connectForm = null;
                form.Dispose();
            };
            _connectForm = form;
            form.Show();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao abrir a prévia do Guardion Connect.", ex);
            MessageBox.Show(
                "Não foi possível abrir a prévia do Guardion Connect.\n\n" + ex.Message,
                AppInfo.AppName,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    /// <summary>Trata "OK"/"OK PARTIAL"/"ERR ..." e mostra a mensagem adequada.</summary>
    private bool HandleResponse(string response, string? successMessage, string? partialMessage = null)
    {
        if (response is "OK" or "OK PARTIAL")
        {
            if (response == "OK PARTIAL")
                Notify(partialMessage ?? "Operação concluída parcialmente.");
            else if (successMessage is not null)
                Notify(successMessage);
            return true;
        }

        if (response.StartsWith("ERR AUTH", StringComparison.Ordinal))
        {
            int remaining = ParseTrailingInt(response);
            Notify(remaining > 0
                ? $"Senha incorreta. Tentativas restantes: {remaining}."
                : "Senha incorreta. Aguarde para tentar de novo.");
            return false;
        }

        if (response.StartsWith("ERR LOCKOUT", StringComparison.Ordinal))
        {
            int seconds = Math.Max(1, ParseTrailingInt(response));
            Notify($"Muitas tentativas. Aguarde {seconds} segundos.");
            return false;
        }

        if (response.StartsWith("ERR WEAK", StringComparison.Ordinal))
        {
            Notify("A nova senha precisa ter pelo menos 6 caracteres.");
            return false;
        }

        if (response.StartsWith("ERR UNAVAILABLE", StringComparison.Ordinal))
        {
            _available = false;
            UpdateMenu();
            Notify("Serviço de proteção indisponível.");
            return false;
        }

        if (response == "ERR BUSY")
        {
            Notify("Aguarde a operação de proteção em andamento.");
            return false;
        }

        if (response == "ERR RESTORE PARTIAL")
        {
            Notify("A desativação falhou e a proteção ficou parcial. Verifique o status e os logs.");
            return false;
        }

        if (response.StartsWith("ERR RESTORE", StringComparison.Ordinal))
        {
            Notify("Não foi possível restaurar o sistema; a proteção foi mantida.");
            RefreshStatusAsync();
            return false;
        }

        if (response.StartsWith("ERR CLEANUP", StringComparison.Ordinal))
        {
            Notify("Sistema restaurado, mas a limpeza não pôde ser agendada. Reinicie e tente desinstalar de novo.");
            return false;
        }

        if (response.StartsWith("ERR TIMEOUT", StringComparison.Ordinal))
        {
            Notify("O serviço demorou para responder. Verifique o status no menu.");
            RefreshStatusAsync();
            return false;
        }

        Notify("Não foi possível concluir a operação.");
        return false;
    }

    private void Notify(string message)
    {
        try
        {
            _notifyIcon.BalloonTipTitle = AppInfo.AppName;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao mostrar notificação.", ex);
        }
    }

    private static int ParseTrailingInt(string response)
    {
        var space = response.LastIndexOf(' ');
        return space >= 0 && int.TryParse(response[(space + 1)..], out int value) ? value : 0;
    }
}
