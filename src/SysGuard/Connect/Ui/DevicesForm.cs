using System.Runtime.InteropServices;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Janela de Dispositivos (Fase 1): mostra quem está próximo, abre a janela de pareamento, mostra o
/// código SAS para comparar e lista/revoga os pares pinados. Nada aqui envia conteúdo: nesta fase a
/// sessão só serve para parear, e parear não autoriza input, clipboard nem arquivos.
/// </summary>
internal sealed class DevicesForm : Form
{
    private readonly ConnectSettings _settings;
    private readonly ConnectIdentity _identity;
    private readonly PeerStore _peers;
    private readonly ConnectAgent _agent;
    private readonly System.Windows.Forms.Timer _timer;

    private readonly Label _status;
    private readonly Button _pairingWindowButton;
    private readonly CheckBox _discoveryBox;
    private readonly CheckBox _dnsSdBox;
    private readonly CheckBox _receiveBox;
    private readonly CheckBox _clipboardBox;
    private readonly CheckBox _autostartBox;
    private readonly CheckBox _inputBox;
    private readonly Button _sendButton;
    private readonly ContextMenuStrip _sendOptions;
    private readonly Button _cancelSendButton;
    private readonly Label _stateLabel;
    private CancellationTokenSource? _sendCts;
    // Fila de envio: Explorer, arrastar-e-soltar e a ilha podem enfileirar vários itens de uma vez.
    private readonly List<string> _pendingSendPaths = new();
    private readonly Button _authButton;
    private readonly Button _controlButton;
    private InputHookThread? _inputHooks;
    private InputCoordinator? _inputCoordinator;
    private SecureChannel? _inputChannel;
    private CancellationTokenSource? _inputActivation;
    private System.Windows.Forms.Timer? _inputTimer;
    private readonly ListView _nearby;
    private readonly Button _pairButton;
    private readonly ListView _pinned;
    private readonly Button _revokeButton;
    private readonly Button _linkButton;
    private readonly Label _footer;

    private readonly Dictionary<Guid, ListViewItem> _nearbyRows = [];
    private readonly Dictionary<string, ListViewItem> _pinnedRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PersistentPeerLink> _links = new(StringComparer.OrdinalIgnoreCase);

    private IPeerSource? _source;
    private long _lastRevision = -1;
    private bool _pairingCountdownVisible;
    private bool _refreshAfterRestore;
    private readonly HashSet<string> _knownAddresses = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownPeerIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _busy;
    private bool _closing;
    private bool _closeAfterSend;

    private readonly bool _ownsAgent;
    private readonly IDisposable _pauseLease;
    private IDisposable? _controlPauseLease;

    public DevicesForm(ConnectSettings settings, ConnectIdentity identity, PeerStore peers, string? initialFile = null,
        ConnectAgent? agent = null, IReadOnlyList<string>? initialPaths = null)
    {
        _settings = settings;
        _identity = identity;
        _peers = peers;
        if (!string.IsNullOrWhiteSpace(initialFile)) _pendingSendPaths.Add(initialFile);
        if (initialPaths is not null)
        {
            foreach (string path in initialPaths)
            {
                if (!string.IsNullOrWhiteSpace(path)
                    && !_pendingSendPaths.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)))
                    _pendingSendPaths.Add(path);
            }
        }
        DarkTheme.Attach(this);

        Text = "Guardion Connect — dispositivos";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(860, 560);
        Size = new Size(1000, 640);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 52,
            Padding = new Padding(12, 10, 12, 4),
            Text = "Dispositivos próximos e pares autorizados\r\n"
                   + "Parear exige conferir o mesmo código de 6 dígitos nos dois dispositivos. "
                   + "Arquivos, clipboard e controle remoto exigem autorização.",
        };

        var top = new Panel { Dock = DockStyle.Top, Height = 101, Padding = new Padding(12, 2, 12, 2) };
        _status = new Label
        {
            AutoSize = false,
            Location = new Point(0, 0),
            Size = new Size(585, 32),
            Text = "Iniciando...",
        };
        _pairingWindowButton = new Button
        {
            Text = "Abrir janela de pareamento (2 min)",
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Location = new Point(top.ClientSize.Width - 262, 4),
            Size = new Size(250, 30),
        };
        _pairingWindowButton.Click += (_, _) => TogglePairingWindow();
        _discoveryBox = new CheckBox
        {
            Text = "Ver dispositivos próximos (UDP " + DiscoveryOptions.DefaultPort + ")",
            AutoSize = true,
            Location = new Point(4, 49),
        };
        _discoveryBox.CheckedChanged += (_, _) => OnDiscoveryToggled();
        _dnsSdBox = new CheckBox
        {
            Text = "Usar DNS-SD (mDNS)",
            AutoSize = true,
            Location = new Point(440, 49),
            Checked = _settings.UseDnsSd,
        };
        _dnsSdBox.CheckedChanged += (_, _) => OnTransportChanged();
        top.Controls.Add(_status);
        top.Controls.Add(_pairingWindowButton);
        _receiveBox = new CheckBox
        {
            Text = "Receber arquivos (Downloads)",
            AutoSize = true,
            Location = new Point(620, 38),
            Checked = _settings.AutoReceiveFiles,
        };
        _receiveBox.CheckedChanged += (_, _) => OnReceiveToggled();

        _clipboardBox = new CheckBox
        {
            Text = "Clipboard do Connect",
            AutoSize = true,
            Location = new Point(800, 38),
            Checked = _settings.ClipboardEnabled,
        };
        _clipboardBox.CheckedChanged += (_, _) => OnClipboardToggled();

        _autostartBox = new CheckBox
        {
            Text = "Iniciar com o Windows",
            AutoSize = true,
            Location = new Point(620, 62),
            Checked = new AutostartManager(new WindowsAutostartStore(), AutostartManager.ResolveExecutable()).IsEnabled,
        };
        _autostartBox.CheckedChanged += (_, _) => OnAutostartToggled();

        _inputBox = new CheckBox
        {
            Text = "Aceitar controle remoto",
            AutoSize = true,
            Checked = _settings.InputEnabled,
        };
        _inputBox.CheckedChanged += (_, _) => OnInputToggled();

        _stateLabel = new Label
        {
            AutoSize = true,
            Location = new Point(4, 30),
            ForeColor = Color.DarkOrange,
            Text = "● pausado (tela cheia)",
            Visible = false,
        };

        var optionsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = false,
        };

        _receiveBox.AutoSize = true;
        _receiveBox.Margin = new Padding(0, 6, 18, 0);
        _clipboardBox.AutoSize = true;
        _clipboardBox.Margin = new Padding(0, 6, 18, 0);
        _inputBox.AutoSize = true;
        _inputBox.Margin = new Padding(0, 6, 18, 0);
        _autostartBox.AutoSize = true;
        _autostartBox.Margin = new Padding(0, 6, 18, 0);

        optionsFlow.Controls.Add(_receiveBox);
        optionsFlow.Controls.Add(_clipboardBox);
        optionsFlow.Controls.Add(_inputBox);
        optionsFlow.Controls.Add(_autostartBox);

        top.Controls.Add(_discoveryBox);
        top.Controls.Add(optionsFlow);
        top.Controls.Add(_stateLabel);

        top.Controls.Add(_dnsSdBox);



        var lists = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(12, 4, 12, 4),
        };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

        _nearby = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _nearby.Columns.Add("Próximo", 170);
        _nearby.Columns.Add("Endereço", 150);
        _nearby.Columns.Add("Estado", 150);
        _nearby.SizeChanged += (_, _) => FitColumns(_nearby, 36, 34, 30);
        _nearby.SelectedIndexChanged += (_, _) => UpdateButtons();

        var nearbyPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 0, 6, 0) };
        var nearbyButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 40,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };
        _pairButton = new Button { Text = "Parear com o selecionado", Size = new Size(210, 30) };
        _pairButton.Click += (_, _) => PairSelected();
        nearbyButtons.Controls.Add(_pairButton);
        var nearbyTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Text = "Vistos na rede (anúncio não autenticado)",
        };
        nearbyPanel.Controls.Add(_nearby);
        nearbyPanel.Controls.Add(nearbyButtons);
        nearbyPanel.Controls.Add(nearbyTitle);

        _pinned = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _pinned.Columns.Add("Par autorizado", 150);
        _pinned.Columns.Add("Fingerprint", 190);
        _pinned.Columns.Add("Pareado em", 100);
        _pinned.Columns.Add("Link", 130);
        _pinned.SizeChanged += (_, _) => FitColumns(_pinned, 29, 29, 20, 22);
        _pinned.SelectedIndexChanged += (_, _) => UpdateButtons();

        var pinnedPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 0, 0, 0) };
        var pinnedButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
        };
        _linkButton = new Button { Text = "Conectar (heartbeat)", Size = new Size(150, 30) };
        _linkButton.Click += (_, _) => ToggleLink();
        _sendButton = new Button { Text = "Enviar arquivo...", Size = new Size(120, 30) };
        _sendOptions = new ContextMenuStrip();
        _sendOptions.Items.Add("Arquivo...", null, (_, _) => SendFile());
        _sendOptions.Items.Add("Pasta (ZIP)...", null, (_, _) => SendFile(folder: true));
        DarkTheme.Apply(_sendOptions);
        _sendButton.Click += (_, _) =>
        {
            if (_pendingSendPaths.Count > 0) SendFile();
            else _sendOptions.Show(_sendButton, new Point(0, _sendButton.Height));
        };
        _cancelSendButton = new Button { Text = "Cancelar envio", Size = new Size(120, 30), Enabled = false };
        _cancelSendButton.Click += (_, _) => CancelSend();
        _authButton = new Button { Text = "Autorizações...", Size = new Size(130, 30) };
        _authButton.Click += (_, _) => ShowAuthorizations();
        _controlButton = new Button { Text = "Controlar o outro PC", Size = new Size(160, 30) };
        _controlButton.Click += (_, _) => ToggleControl();
        _revokeButton = new Button { Text = "Revogar", Size = new Size(100, 30) };
        _revokeButton.Click += (_, _) => RevokeSelected();
        pinnedButtons.Controls.Add(_linkButton);
        pinnedButtons.Controls.Add(_sendButton);
        pinnedButtons.Controls.Add(_cancelSendButton);
        pinnedButtons.Controls.Add(_authButton);
        pinnedButtons.Controls.Add(_controlButton);
        pinnedButtons.Controls.Add(_revokeButton);
        var pinnedTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Text = "Pares com pin — arraste arquivos ou pastas para a janela para enviar ao selecionado",
        };
        pinnedPanel.Controls.Add(_pinned);
        pinnedPanel.Controls.Add(pinnedButtons);
        pinnedPanel.Controls.Add(pinnedTitle);

        lists.Controls.Add(nearbyPanel, 0, 0);
        lists.Controls.Add(pinnedPanel, 1, 0);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 78, Padding = new Padding(12, 4, 12, 8) };
        _footer = new Label { Dock = DockStyle.Fill, AutoSize = false, Text = string.Empty };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = true,
        };
        var close = new Button { Text = "Fechar", Size = new Size(100, 30) };
        close.Click += (_, _) => Close();
        var copyId = new Button { Text = "Meu código", Size = new Size(110, 30) };
        copyId.Click += (_, _) => ShowMyIdentity();
        var transfersButton = new Button { Text = "Transferências...", Size = new Size(120, 30) };
        transfersButton.Click += (_, _) => ShowTransfers();
        var doctorButton = new Button { Text = "Verificar conexão...", Size = new Size(140, 30) };
        doctorButton.Click += (_, _) => ShowDoctor();
        var shellButton = new Button { Text = ShellIntegration.IsInstalledForUi() ? "Explorer: ligado" : "Explorer: desligado", Size = new Size(140, 30) };
        shellButton.Click += (_, _) => ToggleShellIntegration(shellButton);
        var openLog = new Button { Text = "Abrir log", Size = new Size(100, 30) };
        openLog.Click += (_, _) => OpenLog();
        buttons.Controls.Add(close);
        buttons.Controls.Add(openLog);
        buttons.Controls.Add(copyId);
        buttons.Controls.Add(transfersButton);
        buttons.Controls.Add(doctorButton);
        buttons.Controls.Add(shellButton);
        bottom.Controls.Add(_footer);
        bottom.Controls.Add(buttons);

        Controls.Add(lists);
        Controls.Add(bottom);
        Controls.Add(top);
        Controls.Add(header);

        _ownsAgent = agent is null;
        _agent = agent ?? ConnectAgentHost.CreateAgent(_settings, _identity, _peers);
        _agent.TransferCompleted += OnTransferCompleted;
        _agent.PairingRequested += OnPairingRequested;
        _agent.Changed += OnAgentChanged;
        _pauseLease = _agent.AcquirePauseMonitor();

        if (_agent.Start(out var agentError))
        {
            _footer.Text = "Agente escutando TCP " + _agent.Port + ".";
            _source = _agent.Discovery;
        }
        else
        {
            _footer.Text = agentError ?? "Agente não iniciou.";
            _footer.ForeColor = Color.Firebrick;
        }

        RefreshLists();

        if (_settings.HasConsent && _settings.PreviewEnabled)
        {
            _discoveryBox.Checked = true;
        }

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        // Veio da ilha (SysGuardHost.Send): já entra na fila com a mesma regra de auto-seleção/autoenvio
        // de QueueSendPaths. O initialFile do Explorer continua só enfileirado, sem autoenvio.
        if (initialPaths is { Count: > 0 }) QueueSendPaths(initialPaths);
    }

    private void OnAgentChanged() => BeginInvokeSafe(RefreshLists);

    private void OnTransferCompleted(TransferResult result) => BeginInvokeSafe(() =>
    {
        _footer.ForeColor = result.Ok ? Color.DarkGreen : Color.Firebrick;
        _footer.Text = result.Ok
            ? "Arquivo recebido: '" + result.FileName + "' (" + result.Bytes + " bytes) em " + result.LocalPath
            : "Recebimento não concluído: " + (result.Error ?? "erro");
        RefreshLists();
    });

    internal void SelectExplorerFile(string path)
    {
        AddPendingSendPath(path);
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = (Directory.Exists(path) ? "Pasta selecionada: " : "Arquivo selecionado: ")
                       + Path.GetFileName(path) + ". Escolha um destinatário e envie.";
    }

    // Acrescenta à fila sem duplicar (mesmo caminho, ignorando maiúsculas) e diz se entrou.
    private bool AddPendingSendPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (_pendingSendPaths.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))) return false;
        _pendingSendPaths.Add(path);
        return true;
    }

    /// <summary>Enfileira itens vindos da ilha para enviar ao par pinado; com um único par autorizado, envia já.</summary>
    public void QueueSendPaths(IReadOnlyList<string> paths)
    {
        if (paths is null) return;
        foreach (string path in paths)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            AddPendingSendPath(path);
        }

        if (_pendingSendPaths.Count == 0) return;

        // A mesma regra de SendDroppedAsync: um único par pinado já entra selecionado.
        if (_pinned.SelectedItems.Count == 0 && _pinned.Items.Count == 1) _pinned.Items[0].Selected = true;
        UpdateButtons();

        if (_pinned.Items.Count == 1 && _pinned.SelectedItems.Count == 1)
        {
            string peerId = (string)_pinned.SelectedItems[0].Tag!;
            if (_peers.TryGet(peerId, out var peer) && peer?.Authorizations.FileSend == true)
            {
                _ = SendFileAsync();
                return;
            }
        }

        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = "Selecione o PC que vai receber e clique em \"Enviar arquivo...\" para enviar "
                       + (_pendingSendPaths.Count == 1
                           ? "'" + Path.GetFileName(_pendingSendPaths[0]) + "'"
                           : _pendingSendPaths.Count + " itens") + ".";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            _timer?.Dispose();
            _sendOptions?.Dispose();
            if (_inputActivation is not null) StopControl("janela fechada");
            _sendCts?.Cancel();
            _sendCts = null;
            foreach (var link in _links.Values) link.Dispose();
            _links.Clear();
            _source = null;
            _agent.Changed -= OnAgentChanged;
            _agent.PairingRequested -= OnPairingRequested;
            _agent.TransferCompleted -= OnTransferCompleted;
            _pauseLease.Dispose();
            if (_agent.IsPairingOpen) _agent.ClosePairingWindow();
            if (_ownsAgent) _agent.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && _sendCts is { } transfer)
        {
            e.Cancel = true;
            _closeAfterSend = true;
            transfer.Cancel();
        }
        base.OnFormClosing(e);
    }

    private void OnTick()
    {
        if (WindowState == FormWindowState.Minimized) return;
        if (_refreshAfterRestore)
        {
            _refreshAfterRestore = false;
            RefreshLists();
        }

        if (_pairingCountdownVisible)
        {
            UpdatePairingButton();
            if (!_pairingCountdownVisible) UpdateStatus();
        }
        _stateLabel.Visible = _agent.IsPaused;

        var discovery = _source;
        if (discovery is null) return;

        long revision = discovery.Revision;
        if (revision == _lastRevision) return;

        _lastRevision = revision;
        RefreshNearby(discovery.SnapshotPeers());
    }

    private static void FitColumns(ListView list, params int[] percentages)
    {
        int width = list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
        if (width <= 0) return;

        for (int index = 0; index < percentages.Length; index++)
            list.Columns[index].Width = width * percentages[index] / 100;
    }

    private void TogglePairingWindow()
    {
        if (!_agent.IsRunning)
        {
            _footer.Text = "Sem agente ativo não há como aceitar pareamento neste PC.";
            _footer.ForeColor = Color.Firebrick;
            return;
        }

        if (_agent.IsPairingOpen) _agent.ClosePairingWindow();
        else _agent.OpenPairingWindow();

        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = _agent.IsPairingOpen
            ? "Janela de pareamento aberta: outro dispositivo pode pedir para parear por alguns minutos."
            : "Janela de pareamento fechada.";
        UpdateButtons();
        UpdatePairingButton();
        UpdateStatus();
    }

    private void UpdatePairingButton()
    {
        _pairingCountdownVisible = false;
        if (!_agent.IsRunning)
        {
            _pairingWindowButton.Enabled = false;
            _pairingWindowButton.Text = "Abrir janela de pareamento";
            return;
        }

        _pairingWindowButton.Enabled = true;
        var left = _agent.PairingRemaining;
        _pairingCountdownVisible = left > TimeSpan.Zero;
        _pairingWindowButton.Text = left > TimeSpan.Zero
            ? "Janela aberta: " + left.Minutes.ToString("0", CultureInfo.InvariantCulture) + ":"
              + left.Seconds.ToString("00", CultureInfo.InvariantCulture) + " (fechar)"
            : "Abrir janela de pareamento (2 min)";
    }

    private void OnDiscoveryToggled()
    {
        if (_closing) return;

        if (!_discoveryBox.Checked)
        {
            _settings.Disable();
            StopDiscovery();
            return;
        }

        if (!_settings.HasConsent)
        {
            using var dialog = new ConsentDialog();
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                _discoveryBox.Checked = false;
                return;
            }

        }

        bool enabled = _settings.HasConsent
            ? _settings.PreviewEnabled || _settings.SetPreviewEnabled(true)
            : _settings.GrantConsentAndEnable();
        if (enabled) StartDiscovery();
        else
        {
            _discoveryBox.Checked = false;
            _footer.Text = "Não foi possível salvar a opção de descoberta.";
            _footer.ForeColor = Color.Firebrick;
        }
    }

    private void OnAutostartToggled()
    {
        if (_closing) return;

        var manager = new AutostartManager(new WindowsAutostartStore(), AutostartManager.ResolveExecutable());
        bool ok = _autostartBox.Checked ? manager.Enable(out var error) : manager.Disable(out error);

        _footer.ForeColor = ok ? SystemColors.ControlText : Color.Firebrick;
        _footer.Text = ok
            ? (_autostartBox.Checked
                ? "Connect vai iniciar com o Windows (somente o agente, sem janela)."
                : "Connect não inicia mais com o Windows.")
            : "Não foi possível gravar o autostart: " + error;

        if (!ok) _autostartBox.Checked = manager.IsEnabled;
    }

    private void OnClipboardToggled()
    {
        if (_closing) return;

        _settings.SetClipboardEnabled(_clipboardBox.Checked);
        _agent.RefreshClipboardWatcher();

        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = _clipboardBox.Checked
            ? "Clipboard do Connect ligado: só itens permitidos saem, e só para pares com autorização de clipboard."
            : "Clipboard do Connect desligado: nada é lido nem enviado.";
    }

    /// <summary>
    /// Liga/desliga o controle do outro PC: gancho e coordenador em um canal autenticado próprio.
    /// Exige confirmação porque, ao cruzar a borda, o mouse e o teclado passam a agir na outra máquina.
    /// Ctrl+Alt+Pause solta na hora, e "Parar controle" encerra.
    /// </summary>
    private void ToggleControl()
    {
        if (_inputActivation is not null)
        {
            StopControl("encerrado pelo usuário");
            return;
        }

        if (_pinned.SelectedItems.Count == 0) return;

        string peerId = (string)_pinned.SelectedItems[0].Tag!;
        string peerName = _pinned.SelectedItems[0].Text;
        if (!_links.TryGetValue(peerId, out var link) || !link.IsConnected)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Conecte o link com o par antes de controlar.";
            return;
        }

        var edge = ChooseCaptureEdge(peerName);
        if (edge is null) return;
        if (edge != _settings.RemoteCaptureEdge && !_settings.SetRemoteCaptureEdge(edge.Value))
            ConnectLog.Warn("Connect: não foi possível salvar a borda de captura.");

        string side = edge == ScreenEdge.Left ? "esquerda" : "direita";
        string ready = "Controle ligado: cruze a borda " + side + " externa para levar o mouse para '" + peerName
                       + "'. Segure Shift ao cruzar para forçar por 10 s em tela cheia.";
        // Sem administrador, o Windows não entrega o mouse ao gancho quando uma janela de administrador
        // está em foco: a borda simplesmente para de funcionar. Avisa em vez de falhar em silêncio.
        if (!IsRunningAsAdministrator())
            ready += " Atenção: o Connect está aberto sem administrador; com uma janela de administrador em foco, o mouse não passa para o outro PC.";
        var options = new CaptureOptions { RemoteEdge = edge.Value, EnterTimeout = TimeSpan.FromSeconds(1) };
        var activation = new CancellationTokenSource();
        _inputActivation = activation;
        var token = activation.Token;
        bool dialing = false;
        long retryAfter = 0;

        _inputHooks = new InputHookThread(
            onMouse: mouse => _inputCoordinator?.OnMouse(mouse) ?? false,
            onKey: key => _inputCoordinator?.OnKey(key) ?? false,
            dryRun: false);
        if (!_inputHooks.Start(out var hookError))
        {
            StopControl("não foi possível instalar o gancho: " + hookError);
            return;
        }

        _inputTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _inputTimer.Tick += async (_, _) =>
        {
            if (_inputActivation != activation || dialing) return;
            if (!_links.TryGetValue(peerId, out var current) || current != link || !_peers.IsPaired(peerId))
            {
                StopControl("link encerrado");
                return;
            }

            if (_inputCoordinator is { } coordinator)
            {
                await coordinator.TickAsync(token);
                if (_inputActivation != activation) return;
                if (!coordinator.IsDisconnected && link.IsConnected)
                {
                    if (!coordinator.IsSuppressing && !_busy)
                    {
                        string? refusal = coordinator.CaptureRefusal;
                        _footer.ForeColor = refusal is null ? SystemColors.ControlText : Color.DarkOrange;
                        _footer.Text = refusal switch
                        {
                            InputGate.PausedReason => peerName + " está em tela cheia. Saia dela no destino, afaste o mouse da borda e tente de novo (ou segure Shift ao cruzar para forçar por 10 s).",
                            { } reason => peerName + " recusou o controle (" + reason + "). Afaste o mouse da borda para tentar de novo.",
                            _ => ready,
                        };
                    }
                    return;
                }

                CloseControlChannel();
            }

            if (!_busy) _footer.Text = "Mouse local. Reconectando o controle com '" + peerName + "'...";
            if (!link.IsConnected || Environment.TickCount64 < retryAfter) return;

            dialing = true;
            try
            {
                var connection = await _agent.ConnectToPeerAsync(peerId, token);
                if (_inputActivation != activation || _closing)
                {
                    connection.Channel?.Dispose();
                    return;
                }
                if (connection.Channel is not { } channel)
                {
                    ConnectLog.Info("Connect: reconexão do controle pendente: " + connection.Error + ".");
                    return;
                }

                _inputChannel = channel;
                _controlPauseLease ??= _agent.AcquirePauseMonitor();
                _inputCoordinator = new InputCoordinator(channel, DisplayLayout.Enumerate(), options, anchorPointer: SetCursorPos, isPaused: () => _agent.IsPaused);
                _inputCoordinator.Start();
                ConnectLog.Info("Connect: canal de controle pronto para '" + peerName + "'.");
                if (!_busy)
                {
                    _footer.ForeColor = SystemColors.ControlText;
                    _footer.Text = ready;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                ConnectLog.Warn("Connect: falha no canal de controle: " + ex.Message);
                if (_inputActivation == activation) CloseControlChannel();
            }
            finally
            {
                dialing = false;
                retryAfter = Environment.TickCount64 + 1500;
            }
        };
        _inputTimer.Start();
        UpdateButtons();
    }

    private ScreenEdge? ChooseCaptureEdge(string peerName)
    {
        using var dialog = new Form
        {
            Text = "Controlar " + peerName,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            ClientSize = new Size(420, 190),
            AutoScaleMode = AutoScaleMode.Dpi,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
        };
        var label = new Label { Text = "Borda externa para entrar no outro PC", AutoSize = true, Location = new Point(16, 14) };
        var sides = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(16, 36),
            Width = 180,
            AccessibleName = label.Text,
        };
        sides.Items.AddRange(["Esquerda", "Direita"]);
        sides.SelectedIndex = _settings.RemoteCaptureEdge == ScreenEdge.Left ? 0 : 1;
        var help = new Label
        {
            Text = "Ao cruzar a borda, mouse e teclado passam para o outro PC.\r\n"
                   + "Ctrl+Alt+Pause ou Ctrl+Alt+Esc devolve o controle.\r\n"
                   + "Shift na travessia força a entrada por 10 s se o outro PC estiver em tela cheia.",
            Location = new Point(16, 72),
            Size = new Size(388, 56),
        };
        var start = new Button { Text = "Iniciar", DialogResult = DialogResult.OK, Bounds = new Rectangle(204, 144, 94, 30) };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(306, 144, 98, 30) };
        dialog.Controls.AddRange([label, sides, help, start, cancel]);
        DarkTheme.Attach(dialog);
        dialog.AcceptButton = start;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK
            ? (sides.SelectedIndex == 0 ? ScreenEdge.Left : ScreenEdge.Right)
            : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    // Arrastar e soltar do Explorer. O Connect roda como administrador (senão a borda falha com janela
    // de administrador em foco), e o Windows bloqueia o arrastar OLE de um Explorer comum para um
    // processo elevado. WM_DROPFILES pode ser liberado com ChangeWindowMessageFilterEx, então usa ele.
    private const int WmDropFiles = 0x0233;
    private const int WmCopyData = 0x004A;
    private const int WmCopyGlobalData = 0x0049;
    private const uint MsgfltAllow = 1;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        foreach (int message in new[] { WmDropFiles, WmCopyData, WmCopyGlobalData })
            ChangeWindowMessageFilterEx(Handle, (uint)message, MsgfltAllow, IntPtr.Zero);
        DragAcceptFiles(Handle, true);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmDropFiles)
        {
            var paths = ReadDroppedPaths(m.WParam);
            if (paths.Count > 0) BeginInvoke(new Action(() => _ = SendDroppedAsync(paths)));
            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);
    }

    private static List<string> ReadDroppedPaths(IntPtr drop)
    {
        var paths = new List<string>();
        try
        {
            uint count = DragQueryFile(drop, 0xFFFFFFFF, null, 0);
            for (uint i = 0; i < count; i++)
            {
                uint length = DragQueryFile(drop, i, null, 0);
                if (length == 0) continue;
                var buffer = new char[length + 1];
                if (DragQueryFile(drop, i, buffer, (uint)buffer.Length) > 0)
                    paths.Add(new string(buffer, 0, (int)length));
            }
        }
        finally
        {
            DragFinish(drop);
        }

        return paths;
    }

    /// <summary>Envia, um por vez, os arquivos e pastas soltos na janela para o par selecionado.</summary>
    private async Task SendDroppedAsync(IReadOnlyList<string> paths)
    {
        if (_closing) return;
        if (_busy)
        {
            _footer.ForeColor = Color.DarkOrange;
            _footer.Text = "Espere o envio atual terminar e arraste de novo.";
            return;
        }

        if (_pinned.SelectedItems.Count == 0 && _pinned.Items.Count == 1) _pinned.Items[0].Selected = true;
        if (_pinned.SelectedItems.Count == 0)
        {
            _footer.ForeColor = Color.DarkOrange;
            _footer.Text = "Selecione em \"Pares com pin\" o PC que vai receber e arraste de novo.";
            return;
        }

        string peerId = (string)_pinned.SelectedItems[0].Tag!;
        if (!_peers.TryGet(peerId, out var peer) || peer?.Authorizations.FileSend != true)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Permita o envio de arquivos para este par em Autorizações.";
            return;
        }

        foreach (string path in paths)
        {
            if (_closing) return;
            if (!Directory.Exists(path) && !File.Exists(path)) continue;

            // Um por vez, como antes: entra na fila, o envio consome e o próximo só entra depois.
            // A derivação de pasta pelo caminho acontece dentro de SendFileAsync.
            AddPendingSendPath(path);
            await SendFileAsync();
            // Se o envio nem começou (ex.: autorização revogada no meio), o item não fica na fila — igual ao pending antigo.
            _pendingSendPaths.RemoveAll(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase));
        }
    }

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr drop, uint index, [Out] char[]? file, uint size);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr drop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr filterStatus);

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    private void StopControl(string reason)
    {
        ControlTrace.Write("manual-stop",
            ("reason", reason), ("coordinatorState", _inputCoordinator?.State.ToString() ?? "null"));
        _inputTimer?.Stop();
        _inputTimer?.Dispose();
        _inputTimer = null;

        _inputHooks?.Dispose();
        _inputHooks = null;

        var activation = _inputActivation;
        _inputActivation = null;
        activation?.Cancel();
        activation?.Dispose();
        CloseControlChannel();

        _footer.Text = "Controle encerrado (" + reason + ").";
        if (!_closing) UpdateButtons();
    }

    private void CloseControlChannel()
    {
        var coordinator = _inputCoordinator;
        _inputCoordinator = null;

        if (coordinator is not null)
        {
            try
            {
                coordinator.EmergencyReleaseAsync("canal encerrado", CancellationToken.None).Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // Canal já caiu: o outro lado solta sozinho.
            }

            coordinator.Dispose();
        }

        _inputChannel?.Dispose();
        _inputChannel = null;
        _controlPauseLease?.Dispose();
        _controlPauseLease = null;
    }

    /// <summary>Cancela o envio em curso (o receptor apaga o parcial; o histórico registra "cancelado").</summary>
    private void CancelSend()
    {
        try
        {
            _sendCts?.Cancel();
            _footer.Text = "Cancelando o envio...";
        }
        catch (ObjectDisposedException)
        {
            // Já terminou.
        }
    }

    private void OnInputToggled()
    {
        if (_closing) return;

        _settings.SetInputEnabled(_inputBox.Checked);
        _agent.RefreshPauseMonitor();
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = _inputBox.Checked
            ? "Esta máquina aceita controle remoto dos pares autorizados (Ctrl+Alt+Pause solta na hora)."
            : "Controle remoto desligado: pedidos de captura são recusados.";
    }

    /// <summary>Abre as quatro autorizações do par selecionado — parear não autoriza nada.</summary>
    private void ShowAuthorizations()
    {
        if (_pinned.SelectedItems.Count == 0) return;

        string peerId = (string)_pinned.SelectedItems[0].Tag!;
        if (!_peers.TryGet(peerId, out var record) || record is null) return;

        using var dialog = new AuthorizationsDialog(record.DisplayName, record.Authorizations, _settings.InputEnabled);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var updated = record with { Authorizations = dialog.Result };
        if (!_peers.Upsert(updated, out var error))
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Não foi possível gravar as autorizações: " + error;
            return;
        }

        if (record.Authorizations.Clipboard && !dialog.Result.Clipboard)
            _agent.RevokeClipboard(peerId);

        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = "Autorizações de '" + record.DisplayName + "' atualizadas"
                       + (dialog.Result.Input ? " (controle remoto ligado)." : ".");
        RefreshLists();
    }
    private void OnReceiveToggled()
    {
        if (_closing) return;

        _settings.SetAutoReceiveFiles(_receiveBox.Checked);
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = _receiveBox.Checked
            ? "Recebimento automático ligado: pares com autorização de envio podem enviar arquivos para " + KnownDownloads.Resolve() + "."
            : "Recebimento automático desligado: ofertas de arquivo são recusadas.";
    }

    /// <summary>
    /// Envia um arquivo para o par pinado selecionado em um canal autenticado próprio.
    /// </summary>
    private async void SendFile(bool folder = false) => await SendFileAsync(folder);

    private async Task SendFileAsync(bool folder = false)
    {
        if (_busy || _pinned.SelectedItems.Count == 0) return;

        string peerId = (string)_pinned.SelectedItems[0].Tag!;
        if (!_peers.TryGet(peerId, out var peer) || peer?.Authorizations.FileSend != true)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Permita o envio de arquivos para este par em Autorizações.";
            return;
        }

        // Um item por vez: a fila é consumida na ordem; o diálogo só abre quando não há nada na fila.
        while (true)
        {
            string chosen;
            bool itemFolder;
            bool fromQueue = _pendingSendPaths.Count > 0;
            if (fromQueue)
            {
                // Veio do Explorer, de soltar na janela ou da ilha: consome uma vez só, e a pasta
                // é derivada do caminho (o parâmetro folder só vale para o diálogo abaixo).
                chosen = _pendingSendPaths[0];
                _pendingSendPaths.RemoveAt(0);
                itemFolder = Directory.Exists(chosen);
            }
            else if (folder)
            {
                using var dialog = new FolderBrowserDialog
                {
                    Description = "Escolha a pasta para enviar como ZIP",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false,
                };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                chosen = dialog.SelectedPath;
                itemFolder = true;
            }
            else
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Enviar arquivo pelo Guardion Connect",
                    CheckFileExists = true,
                    Multiselect = false,
                };

                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                chosen = dialog.FileName;
                itemFolder = false;
            }

            SetBusy(itemFolder ? "Compactando a pasta para enviar..." : "Preparando o arquivo para enviar...");
            using var sendCancellation = new CancellationTokenSource();
            _sendCts = sendCancellation;
            var sendToken = sendCancellation.Token;
            _cancelSendButton.Enabled = true;

            TransferResult result;
            try
            {
                result = await Task.Run(async () =>
                {
                    using var archive = itemFolder
                        ? await FolderSendArchive.CreateAsync(chosen, Path.Combine(ConnectPaths.Root, "outgoing"), sendToken).ConfigureAwait(false)
                        : null;
                    var sender = archive?.CreateSender();
                    if (sender is null && (!FileSender.TryCreate(chosen, out sender, out var error, token: sendToken) || sender is null))
                        return new TransferResult(TransferOutcome.Failed, null, 0, error, null);

                    using var file = sender;
                    string name = file.FileName;
                    long total = file.Size;
                    BeginInvokeSafe(() => SetBusy("Enviando " + name + " (" + total + " bytes)..."));
                    var progress = new Progress<long>(sent => BeginInvokeSafe(() =>
                    {
                        if (_sendCts != sendCancellation) return;
                        int percent = (int)Math.Clamp(sent * 100 / total, 0, 100);
                        _footer.Text = "Enviando " + name + ": " + percent + "% (" + sent + " de " + total + " bytes).";
                    }));

                    bool IsSendAuthorized() =>
                        _peers.TryGet(peerId, out var current) && current?.Authorizations.FileSend == true;
                    return await FileTransferDriver.SendWithRetryAsync(
                        async (_, token) =>
                        {
                            if (!IsSendAuthorized()) return null;
                            var connection = await _agent.ConnectToPeerAsync(peerId, token).ConfigureAwait(false);
                            return connection.Channel;
                        },
                        file, peerId, new TransferHistoryStore(), progress, token: sendToken,
                        canSend: IsSendAuthorized).ConfigureAwait(false);
                }, sendToken);
            }
            catch (OperationCanceledException) when (sendToken.IsCancellationRequested)
            {
                result = new TransferResult(TransferOutcome.Canceled, null, 0, "cancelado", null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or NotSupportedException)
            {
                result = new TransferResult(TransferOutcome.Failed, null, 0, ex.Message, null);
            }
            finally
            {
                _sendCts = null;
                if (!_closing)
                {
                    _cancelSendButton.Enabled = false;
                    SetBusy(null);
                }
            }

            if (_closing) return;
            if (_closeAfterSend)
            {
                Close();
                return;
            }
            _footer.ForeColor = result.Ok ? Color.DarkGreen : Color.Firebrick;
            _footer.Text = result.Ok
                ? "Arquivo enviado: '" + result.FileName + "' (" + result.Bytes + " bytes)."
                : "Envio não concluído: " + (result.Error ?? "erro");
            RefreshLists();

            // Item do diálogo não volta ao laço; da fila, o próximo item só sai depois deste.
            if (!fromQueue || _pendingSendPaths.Count == 0) return;
        }
    }

    private void OnTransportChanged()
    {
        if (_closing) return;

        _settings.SetUseDnsSd(_dnsSdBox.Checked);
        if (_discoveryBox.Checked) StartDiscovery();
    }

    private void StartDiscovery()
    {
        if (!_agent.RefreshDiscovery(out var error))
        {
            _source = null;
            _nearbyRows.Clear();
            _nearby.Items.Clear();
            UpdateStatus();
            UpdateButtons();
            _footer.Text = "Descoberta não iniciou: " + error;
            _footer.ForeColor = Color.Firebrick;
            return;
        }

        _source = _agent.Discovery;
        _nearbyRows.Clear();
        _nearby.Items.Clear();
        _lastRevision = -1;
        UpdateStatus();
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = _settings.UseDnsSd
            ? "Descoberta DNS-SD ativa (" + MdnsDiscovery.ServiceType + ")."
            : "Descoberta broadcast ativa em UDP " + DiscoveryOptions.DefaultPort + ".";
    }

    private void StopDiscovery()
    {
        _agent.RefreshDiscovery(out _);
        _source = null;
        _nearbyRows.Clear();
        _nearby.Items.Clear();
        UpdateStatus();
        UpdateButtons();
    }

    private void RefreshLists()
    {
        if (_closing) return;
        if (WindowState == FormWindowState.Minimized)
        {
            _refreshAfterRestore = true;
            return;
        }

        RefreshPinned();
        if (_source is { } source)
        {
            _lastRevision = source.Revision;
            RefreshNearby(source.SnapshotPeers());
        }
        UpdateStatus();
        UpdateButtons();
        UpdatePairingButton();
    }

    private void RefreshNearby(IReadOnlyList<PeerSnapshot> peers)
    {
        ConnectPerformance.PeerUiUpdated();
        var live = new HashSet<Guid>(peers.Select(peer => peer.InstanceId));
        foreach (var stale in _nearbyRows.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _nearby.Items.Remove(_nearbyRows[stale]);
            _nearbyRows.Remove(stale);
        }

        _nearby.BeginUpdate();
        try
        {
            foreach (var peer in peers)
            {
                if (!_nearbyRows.TryGetValue(peer.InstanceId, out var row))
                {
                    row = new ListViewItem(peer.Name);
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.Tag = peer.InstanceId;
                    _nearby.Items.Add(row);
                    _nearbyRows[peer.InstanceId] = row;
                }

                if (row.Text != peer.Name) row.Text = peer.Name;
                var address = peer.Address.ToString();
                if (row.SubItems[1].Text != address) row.SubItems[1].Text = address;
                var status = IsKnownPeer(peer)
                    ? "já pareado"
                    : peer.ServicePort == 0
                        ? "sem agente"
                        : "pronto para parear";
                if (row.SubItems[2].Text != status) row.SubItems[2].Text = status;
            }
        }
        finally
        {
            _nearby.EndUpdate();
        }
    }

    /// <summary>
    /// "Já pareado" só quando o anúncio traz o ID público (DNS-SD) e ele está pinado; o broadcast da
    /// prévia não traz ID, então cai no endereço conhecido — dica de tela, nunca autorização.
    /// </summary>
    private bool IsKnownPeer(PeerSnapshot peer)
    {
        if (peer.PublicId.Length > 0) return _knownPeerIds.Contains(peer.PublicId);
        return _knownAddresses.Contains(SecureChannel.NormalizeHost(peer.Address.ToString()));
    }

    private void RefreshPinned()
    {
        var records = _peers.All();
        _knownAddresses.Clear();
        _knownPeerIds.Clear();
        foreach (var record in records)
        {
            _knownPeerIds.Add(record.Id);
            if (record.LastAddress is { Length: > 0 } address)
                _knownAddresses.Add(SecureChannel.NormalizeHost(address));
        }
        var live = new HashSet<string>(records.Select(record => record.Id), StringComparer.OrdinalIgnoreCase);

        foreach (var stale in _pinnedRows.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _pinned.Items.Remove(_pinnedRows[stale]);
            _pinnedRows.Remove(stale);
        }

        _pinned.BeginUpdate();
        try
        {
            foreach (var record in records)
            {
                if (!_pinnedRows.TryGetValue(record.Id, out var row))
                {
                    row = new ListViewItem(record.DisplayName);
                    row.SubItems.Add(ShortFingerprint(record.Fingerprint));
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.Tag = record.Id;
                    _pinned.Items.Add(row);
                    _pinnedRows[record.Id] = row;
                }

                row.Text = record.DisplayName;
                row.SubItems[1].Text = ShortFingerprint(record.Fingerprint);
                row.SubItems[2].Text = record.PairedAtUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);

                if (row.SubItems.Count < 4) row.SubItems.Add(string.Empty);
                row.SubItems[3].Text = _links.TryGetValue(record.Id, out var link) ? DescribeLink(link.Status) : "—";
            }
        }
        finally
        {
            _pinned.EndUpdate();
        }
    }

    private static string ShortFingerprint(string fingerprint)
    {
        var parts = fingerprint.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 4 ? string.Join(' ', parts[..4]) + "…" : fingerprint;
    }

    private void UpdateStatus()
    {
        var text = _agent.IsRunning
            ? "Agente TCP " + _agent.Port + " · sessões " + _agent.SessionCount
            : "Agente parado";

        text += _agent.IsPairingOpen ? " · janela de pareamento aberta" : " · janela de pareamento fechada";
        text += _source is null ? " · descoberta desligada" : " · descoberta ativa";
        text += "\r\nMeu ID: " + _identity.Fingerprint;

        _status.Text = text;
        _status.ForeColor = _agent.IsRunning ? Color.DarkGreen : Color.Firebrick;
    }

    private void UpdateButtons()
    {
        _pairButton.Enabled = !_busy && SelectedNearby() is not null;
        _revokeButton.Enabled = !_busy && _pinned.SelectedItems.Count > 0;
        _linkButton.Enabled = !_busy && _pinned.SelectedItems.Count > 0;
        _sendButton.Enabled = !_busy && _pinned.SelectedItems.Count > 0;
        _authButton.Enabled = !_busy && _pinned.SelectedItems.Count > 0;
        _controlButton.Enabled = _inputActivation is not null || (!_busy && _pinned.SelectedItems.Count > 0);
        _controlButton.Text = _inputActivation is null ? "Controlar o outro PC" : "Parar controle";
        _linkButton.Text = _pinned.SelectedItems.Count > 0 && _links.ContainsKey((string)_pinned.SelectedItems[0].Tag!)
            ? "Desconectar"
            : "Conectar (heartbeat)";
    }

    private static string DescribeLink(PeerLinkStatus status) => status.State switch
    {
        PeerLinkState.Connected => "conectado",
        PeerLinkState.Connecting => "conectando...",
        PeerLinkState.Degraded => "heartbeat perdido",
        PeerLinkState.Revoked => "revogado",
        _ => status.Attempts > 0 ? "reconectando (" + status.Attempts + ")" : "offline",
    };

    /// <summary>
    /// Liga/desliga o link persistente com o par selecionado: conecta, faz heartbeat e reconecta com
    /// backoff. Serve para provar a sessão; nesta fase ainda não há payload para transportar.
    /// </summary>
    private void ToggleLink()
    {
        if (_pinned.SelectedItems.Count == 0) return;

        string peerId = (string)_pinned.SelectedItems[0].Tag!;
        string peerName = _pinned.SelectedItems[0].Text;

        if (_links.TryGetValue(peerId, out var existing))
        {
            existing.Dispose();
            _links.Remove(peerId);
            _footer.Text = "Link com '" + peerName + "' encerrado.";
        }
        else
        {
            var link = new PersistentPeerLink(
                peerId,
                peerName,
                token => ConnectToPeerAsync(peerId, token),
                () => _peers.IsPaired(peerId),
                runSession: _agent.RunOutgoingSessionAsync);

            link.Changed += _ => BeginInvokeSafe(() =>
            {
                RefreshPinned();
                UpdateButtons();
            });

            _links[peerId] = link;
            link.Start();
            _footer.Text = "Link com '" + peerName + "': conectando com reconexão automática...";
        }

        _footer.ForeColor = SystemColors.ControlText;
        RefreshPinned();
        UpdateButtons();
    }

    private async Task<(IPeerTransport? Transport, string? Error)> ConnectToPeerAsync(string peerId, CancellationToken token)
    {
        var result = await _agent.ConnectToPeerAsync(peerId, token).ConfigureAwait(false);
        return (result.Channel, result.Error);
    }

    private PeerSnapshot? SelectedNearby()
    {
        if (_nearby.SelectedItems.Count == 0 || _source is null) return null;

        var id = (Guid)_nearby.SelectedItems[0].Tag!;
        return _source.SnapshotPeers().FirstOrDefault(peer => peer.InstanceId == id);
    }

    private void PairSelected()
    {
        if (_busy) return;

        var peer = SelectedNearby();
        if (peer is null) return;

        if (peer.ServicePort == 0)
        {
            _footer.Text = "'" + peer.Name + "' está sem agente ativo: peça para abrir a janela de Dispositivos lá.";
            _footer.ForeColor = Color.Firebrick;
            return;
        }

        SetBusy("Conectando a '" + peer.Name + "'...");
        string address = peer.Address.ToString();
        ushort port = peer.ServicePort;

        Task.Run(() => _agent.ConnectForPairingAsync(address, port, TimeSpan.FromSeconds(20), CancellationToken.None))
            .ContinueWith(task => BeginInvokeSafe(() =>
            {
                if (_closing) return;
                SetBusy(null);

                var (attempt, error) = task.IsCompletedSuccessfully
                    ? task.Result
                    : (null, task.Exception?.GetBaseException().Message ?? "falha ao conectar");

                if (attempt is null)
                {
                    _footer.ForeColor = Color.Firebrick;
                    _footer.Text = "Não foi possível iniciar o pareamento: " + (error ?? "erro");
                    return;
                }

                PromptAndPair(attempt);
            }), TaskScheduler.Default);
    }

    private void OnPairingRequested(PairingAttempt attempt) =>
        BeginInvokeSafe(() =>
        {
            if (_closing)
            {
                attempt.Dispose();
                return;
            }

            PromptAndPair(attempt);
        });

    private void PromptAndPair(PairingAttempt attempt)
    {
        if (_busy)
        {
            attempt.Dispose();
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Já existe um pareamento em andamento; a nova tentativa foi recusada.";
            return;
        }

        using var dialog = new PairingDialog(attempt.PeerName, attempt.PeerFingerprint, attempt.SasDisplay, attempt.PeerAddress);
        bool accepted = dialog.ShowDialog(this) == DialogResult.OK;

        SetBusy(accepted ? "Aguardando o outro dispositivo confirmar..." : "Enviando recusa...");

        Task.Run(() => attempt.Confirm(accepted))
            .ContinueWith(task => BeginInvokeSafe(() =>
            {
                if (_closing) return;
                SetBusy(null);

                var outcome = task.IsCompletedSuccessfully
                    ? task.Result
                    : new PairingOutcome(false, false, task.Exception?.GetBaseException().Message ?? "falha");

                _footer.ForeColor = outcome.Success ? Color.DarkGreen : Color.Firebrick;
                _footer.Text = outcome.Success
                    ? "Pareado com '" + attempt.PeerName + "'. As autorizações continuam desligadas."
                    : "Pareamento não concluído: " + (outcome.Error ?? "sem detalhe");

                RefreshLists();
            }), TaskScheduler.Default);
    }

    private void RevokeSelected()
    {
        if (_pinned.SelectedItems.Count == 0) return;

        var id = (string)_pinned.SelectedItems[0].Tag!;
        var name = _pinned.SelectedItems[0].Text;

        var confirm = MessageBox.Show(this,
            "Revogar '" + name + "'? O próximo acesso exige pareamento de novo.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        _peers.Remove(id, out _);
        int closed = _agent.DisconnectPeer(id);
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = "Par revogado: '" + name + "'" + (closed > 0 ? " (sessões encerradas: " + closed + ")" : string.Empty) + ".";
        RefreshLists();
    }

    private void ShowMyIdentity()
    {
        MessageBox.Show(this,
            "Este dispositivo\r\n\r\n" + _identity.Fingerprint + "\r\n\r\n"
            + "ID: " + _identity.Id + "\r\n\r\n"
            + "Confira este fingerprint com o outro dispositivo se quiser comparar sem o código de 6 dígitos.",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Abre o histórico de transferências (só metadados e ações locais).</summary>
    private void ShowTransfers()
    {
        try
        {
            using var form = new TransfersForm();
            form.ShowDialog(this);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Não foi possível abrir as transferências: " + ex.Message;
        }
    }

    /// <summary>
    /// Roda o mesmo diagnóstico do `--connect-doctor` e mostra o relatório num diálogo copiável — sem
    /// sair da janela e sem alterar nada.
    /// </summary>
    private void ShowDoctor()
    {
        try
        {
            var entries = ConnectDoctor.Probe(_settings);
            string report = ConnectDoctor.Format(entries);

            using var dialog = new Form
            {
                Text = "Guardion Connect — diagnóstico",
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(720, 420),
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                AutoScaleMode = AutoScaleMode.Dpi,
            };

            var text = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Dock = DockStyle.Fill,
                Font = new Font(FontFamily.GenericMonospace, 9f),
                Text = report,
            };

            var close = new Button { Text = "Fechar", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 34 };
            var copy = new Button { Text = "Copiar", Dock = DockStyle.Bottom, Height = 34 };
            copy.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(report);
                    _footer.Text = "Relatório copiado.";
                }
                catch (Exception ex) when (ex is ExternalException or ArgumentException)
                {
                    _footer.ForeColor = Color.Firebrick;
                    _footer.Text = "Não foi possível copiar: " + ex.Message;
                }
            };

            dialog.Controls.Add(text);
            dialog.Controls.Add(copy);
            dialog.Controls.Add(close);
            dialog.AcceptButton = close;
            DarkTheme.Attach(dialog);
            dialog.ShowDialog(this);

            _footer.ForeColor = ConnectDoctor.IsHealthy(entries) ? Color.DarkGreen : Color.Firebrick;
            _footer.Text = ConnectDoctor.IsHealthy(entries)
                ? "Diagnóstico sem falhas (avisos não impedem o Connect)."
                : "Diagnóstico encontrou falha(s); veja o relatório.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Diagnóstico falhou: " + ex.Message;
        }
    }
    private void OpenLog()
    {
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);
            if (!File.Exists(ConnectPaths.LogPath))
            {
                _footer.Text = "O log do Connect ainda não existe.";
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = ConnectPaths.LogPath,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _footer.Text = "Não foi possível abrir o log: " + ex.Message;
        }
    }

    private void SetBusy(string? message)
    {
        _busy = message is not null;
        if (message is not null)
        {
            _footer.ForeColor = SystemColors.ControlText;
            _footer.Text = message;
        }

        UseWaitCursor = _busy;
        UpdateButtons();
    }

    private void BeginInvokeSafe(Action action)
    {
        if (_closing || IsDisposed || Disposing) return;

        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // A janela fechou entre o evento e o despacho.
        }
    }

    /// <summary>Aviso de consentimento da descoberta (mesmo texto da prévia).</summary>
    private sealed class ConsentDialog : Form
    {
        public ConsentDialog()
        {
            DarkTheme.Attach(this);
            Text = "Descoberta na rede local";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(560, 250);
            AutoScaleMode = AutoScaleMode.Dpi;

            var text = new Label
            {
                AutoSize = false,
                Location = new Point(16, 14),
                Size = new Size(528, 160),
                Text = "A descoberta envia e recebe anúncios UDP (porta " + DiscoveryOptions.DefaultPort + ") na sua rede "
                       + "local para listar computadores próximos.\r\n\r\n"
                       + "• Nenhum conteúdo, arquivo ou cópia é enviado.\r\n"
                       + "• Nenhuma conexão é feita sem você confirmar o código de 6 dígitos.\r\n"
                       + "• Nada da proteção é alterado.\r\n\r\n"
                       + "Use apenas em rede doméstica ou privada.",
            };

            var accept = new Button { Text = "Entendi", DialogResult = DialogResult.OK, Size = new Size(110, 32), Location = new Point(320, 196) };
            var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Size = new Size(110, 32), Location = new Point(438, 196) };

            Controls.Add(text);
            Controls.Add(accept);
            Controls.Add(cancel);
            AcceptButton = accept;
            CancelButton = cancel;
        }
    }
    /// <summary>Liga/desliga a entrada "Enviar pelo Guardion Connect" no menu de contexto do Explorer.</summary>
    private void ToggleShellIntegration(Button button)
    {
        var integration = new ShellIntegration(new WindowsShellRegistry(), ShellIntegration.ResolveExecutable());

        bool ok = integration.IsInstalled
            ? integration.Uninstall(out var error)
            : integration.Install(out error);

        if (!ok)
        {
            _footer.ForeColor = Color.Firebrick;
            _footer.Text = "Não foi possível atualizar o menu do Explorer: " + error;
            return;
        }

        button.Text = integration.IsInstalled ? "Explorer: ligado" : "Explorer: desligado";
        _footer.ForeColor = SystemColors.ControlText;
        _footer.Text = integration.IsInstalled
            ? "Menu do Explorer ligado: clique com o botão direito num arquivo → 'Enviar pelo Guardion Connect'."
            : "Menu do Explorer desligado.";
    }}
