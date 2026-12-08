using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Janela da prévia de descoberta (Fase 0). Mostra apenas anúncios não autenticados: nada aqui conecta,
/// pareia, envia conteúdo ou toca no bloqueador. A descoberta só começa quando o usuário marca a caixa
/// e confirma o aviso; a escolha fica em HKCU e desmarcar a caixa fecha o socket na hora.
/// </summary>
internal sealed class DiscoveryPreviewForm : Form
{
    private readonly ConnectSettings _settings;
    private readonly bool _startDiscovery;
    private readonly CheckBox _enableBox;
    private readonly Label _consentNote;
    private readonly CheckedListBox _interfaceList;
    private readonly Label _interfaceHint;
    private readonly ListView _peers;
    private readonly Label _status;
    private readonly Button _refreshInterfaces;
    private readonly Button _copyDiagnostics;
    private readonly Button _openLog;
    private readonly Button _close;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly System.Windows.Forms.Timer? _autoClose;
    private readonly Dictionary<Guid, ListViewItem> _rows = [];

    private DiscoveryService? _service;
    private long _lastRevision = -1;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private bool _updating;

    public DiscoveryPreviewForm(ConnectSettings settings, bool startDiscovery = true, TimeSpan? autoCloseAfter = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _startDiscovery = startDiscovery;
        DarkTheme.Attach(this);

        Text = "Guardion Connect — prévia de descoberta";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(780, 540);
        Size = new Size(940, 600);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 58,
            Padding = new Padding(12, 10, 12, 4),
            Text = "Descoberta na rede local (não autenticada)\r\n"
                   + "Nenhuma conexão é feita, nenhum conteúdo é enviado e nada da proteção muda. "
                   + "Um anúncio recebido não prova identidade.",
        };

        var consent = new Panel { Dock = DockStyle.Top, Height = 74, Padding = new Padding(12, 0, 12, 0) };
        _enableBox = new CheckBox
        {
            Text = "Anunciar e ouvir nesta rede local (UDP " + DiscoveryOptions.DefaultPort + ")",
            AutoSize = true,
            Location = new Point(10, 6),
        };
        _enableBox.CheckedChanged += (_, _) => OnEnableChanged();
        _consentNote = new Label
        {
            AutoSize = false,
            Location = new Point(30, 30),
            Size = new Size(860, 40),
            ForeColor = SystemColors.GrayText,
            Text = "Só em rede doméstica/privada. O Windows pode pedir permissão de firewall para o SysGuard "
                   + "nesta primeira escuta — a prévia não eleva. O ajuste fica em HKCU e vale só para esta máquina.",
        };
        consent.Controls.Add(_enableBox);
        consent.Controls.Add(_consentNote);

        var interfaces = new Panel { Dock = DockStyle.Top, Height = 124, Padding = new Padding(12, 2, 12, 2) };
        var interfaceLabel = new Label
        {
            Text = "Interfaces onde o anúncio sai:",
            AutoSize = true,
            Location = new Point(0, 0),
        };
        _interfaceList = new CheckedListBox
        {
            Location = new Point(0, 22),
            Size = new Size(470, 96),
            CheckOnClick = true,
            IntegralHeight = false,
        };
        _interfaceList.ItemCheck += (_, _) => OnInterfaceSelectionChanged();
        _interfaceHint = new Label
        {
            Location = new Point(486, 22),
            Size = new Size(420, 66),
            ForeColor = SystemColors.GrayText,
            Text = "Marque as redes em que o anúncio deve sair. Túnel/VPN e loopback ficam de fora: a prévia é "
                   + "para rede privada aprovada, não para internet.",
        };
        _refreshInterfaces = new Button
        {
            Text = "Atualizar lista",
            Location = new Point(486, 92),
            Size = new Size(120, 28),
        };
        _refreshInterfaces.Click += (_, _) => LoadInterfaces();
        interfaces.Controls.Add(interfaceLabel);
        interfaces.Controls.Add(_interfaceList);
        interfaces.Controls.Add(_interfaceHint);
        interfaces.Controls.Add(_refreshInterfaces);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 78, Padding = new Padding(12, 6, 12, 8) };
        _status = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            Text = "Parado.",
        };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 430,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0),
        };
        _copyDiagnostics = new Button { Text = "Copiar diagnóstico", Size = new Size(150, 30) };
        _copyDiagnostics.Click += (_, _) => CopyDiagnostics();
        _openLog = new Button { Text = "Abrir log", Size = new Size(110, 30) };
        _openLog.Click += (_, _) => OpenLog();
        _close = new Button { Text = "Fechar", Size = new Size(100, 30) };
        _close.Click += (_, _) => Close();
        buttons.Controls.Add(_close);
        buttons.Controls.Add(_openLog);
        buttons.Controls.Add(_copyDiagnostics);

        bottom.Controls.Add(_status);
        bottom.Controls.Add(buttons);

        _peers = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _peers.Columns.Add("Nome", 180);
        _peers.Columns.Add("Endereço", 170);
        _peers.Columns.Add("Versão", 70);
        _peers.Columns.Add("Capacidades", 150);
        _peers.Columns.Add("Último anúncio", 120);
        _peers.Columns.Add("Anúncios", 80);

        var peersHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 12, 4) };
        peersHost.Controls.Add(_peers);

        // Ordem de docking: Fill primeiro, depois as bordas (a última adicionada reserva o topo).
        Controls.Add(peersHost);
        Controls.Add(bottom);
        Controls.Add(interfaces);
        Controls.Add(consent);
        Controls.Add(header);

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        if (autoCloseAfter is { } delay)
        {
            _autoClose = new System.Windows.Forms.Timer
            {
                Interval = (int)Math.Clamp(delay.TotalMilliseconds, 200, 30_000),
            };
            _autoClose.Tick += (_, _) =>
            {
                _autoClose.Stop();
                Close();
            };
            _autoClose.Start();
        }

        LoadInterfaces();

        if (_startDiscovery && _settings.PreviewEnabled && _settings.HasConsent)
        {
            SetEnabledBox(true);
            StartDiscovery();
        }
        else
        {
            UpdateStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _autoClose?.Dispose();
            _service?.Dispose();
            _service = null;
        }

        base.Dispose(disposing);
    }

    private void LoadInterfaces()
    {
        var previouslyChecked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _interfaceList.CheckedItems.OfType<InterfaceRow>()) previouslyChecked.Add(row.Name);

        bool hadItems = _interfaceList.Items.Count > 0;
        var all = DiscoveryNet.EnumerateInterfaces();
        var usable = all.Where(item => item.IsUsable).ToList();

        _updating = true;
        _interfaceList.BeginUpdate();
        try
        {
            _interfaceList.Items.Clear();
            foreach (var item in usable)
            {
                bool check = !hadItems || previouslyChecked.Contains(item.Name);
                _interfaceList.Items.Add(new InterfaceRow(item), check);
            }
        }
        finally
        {
            _interfaceList.EndUpdate();
            _updating = false;
        }

        bool hasUsable = usable.Count > 0;
        _enableBox.Enabled = hasUsable;
        if (hasUsable)
        {
            _interfaceHint.ForeColor = SystemColors.GrayText;
            _interfaceHint.Text = "Marque as redes em que o anúncio deve sair. Túnel/VPN e loopback ficam de fora: "
                                  + "a prévia é para rede privada aprovada, não para internet.";
        }
        else
        {
            _interfaceHint.ForeColor = Color.Firebrick;
            _interfaceHint.Text = "Nenhuma interface privada utilizável agora: "
                                  + (all.Count == 0 ? "nenhum adaptador IPv4 encontrado." : string.Join("; ", all.Select(item => item.Display)))
                                  + ". A descoberta não tem por onde anunciar.";
        }

        _service?.UpdateSelection(SelectedInterfaceNames(), sendToBroadcast: SelectedInterfaceNames().Count > 0);
    }

    private void OnEnableChanged()
    {
        if (_updating) return;

        if (_enableBox.Checked) StartDiscovery();
        else StopDiscovery(userInitiated: true);
    }

    private void StartDiscovery()
    {
        if (_service is not null) return;

        if (!_settings.HasConsent)
        {
            if (!AskConsent())
            {
                SetEnabledBox(false);
                return;
            }

            if (!_settings.GrantConsentAndEnable())
            {
                MessageBox.Show(this,
                    "Não foi possível gravar o consentimento em HKCU. A prévia não vai anunciar.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetEnabledBox(false);
                return;
            }
        }
        else if (!_settings.SetPreviewEnabled(true))
        {
            MessageBox.Show(this,
                "Não foi possível gravar a preferência em HKCU. A prévia não vai anunciar.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetEnabledBox(false);
            return;
        }

        var selected = SelectedInterfaceNames();
        var (major, minor) = AppVersionParts();
        var options = new DiscoveryOptions
        {
            DeviceName = Environment.MachineName,
            AppMajor = major,
            AppMinor = minor,
            InterfaceFilters = selected,
            SendToInterfaceBroadcast = selected.Count > 0,
        };

        var service = new DiscoveryService(options);
        if (!service.Start(out var error))
        {
            service.Dispose();
            MessageBox.Show(this,
                "Não foi possível iniciar a descoberta.\n\n" + error,
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetEnabledBox(false);
            _settings.Disable();
            return;
        }

        _service = service;
        _lastRevision = -1;
        _lastRefresh = DateTimeOffset.MinValue;
        ConnectLog.Info("Connect: prévia ligada na janela; " + _settings.Describe());
        UpdateStatus();
    }

    private void StopDiscovery(bool userInitiated)
    {
        if (_service is null) return;

        _service.Dispose();
        _service = null;
        _rows.Clear();
        _peers.Items.Clear();

        if (userInitiated) _settings.Disable();

        ConnectLog.Info("Connect: prévia desligada na janela.");
        UpdateStatus();
    }

    private void OnInterfaceSelectionChanged()
    {
        if (_updating) return;

        var selected = SelectedInterfaceNames();
        _service?.UpdateSelection(selected, sendToBroadcast: selected.Count > 0);
        UpdateStatus();
    }

    private List<string> SelectedInterfaceNames()
    {
        var names = new List<string>();
        foreach (var row in _interfaceList.CheckedItems.OfType<InterfaceRow>())
        {
            if (row.Interface.IsUsable) names.Add(row.Interface.Name);
        }

        return names;
    }

    private bool AskConsent()
    {
        var answer = MessageBox.Show(this,
            "A prévia vai enviar e receber anúncios UDP (porta " + DiscoveryOptions.DefaultPort + ") na sua "
            + "rede local para listar computadores próximos.\n\n"
            + "• Nenhum conteúdo, arquivo ou cópia é enviado.\n"
            + "• Nenhuma conexão é feita: anúncios não são autenticados.\n"
            + "• Nada da proteção é alterado.\n\n"
            + "Use apenas em rede doméstica ou privada. Ligar a prévia agora?",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);

        return answer == DialogResult.Yes;
    }

    private void OnTick()
    {
        var service = _service;
        if (service is null)
        {
            UpdateStatus();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        long revision = service.Revision;
        if (revision == _lastRevision && now - _lastRefresh < TimeSpan.FromSeconds(2)) return;

        _lastRevision = revision;
        _lastRefresh = now;
        PopulatePeers(service.SnapshotPeers());
        UpdateStatus();
    }

    private void PopulatePeers(IReadOnlyList<PeerSnapshot> peers)
    {
        var live = new HashSet<Guid>(peers.Select(peer => peer.InstanceId));
        foreach (var stale in _rows.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _peers.Items.Remove(_rows[stale]);
            _rows.Remove(stale);
        }

        _peers.BeginUpdate();
        try
        {
            foreach (var peer in peers)
            {
                if (!_rows.TryGetValue(peer.InstanceId, out var row))
                {
                    row = new ListViewItem(peer.Name);
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.SubItems.Add(string.Empty);
                    row.Tag = peer.InstanceId;
                    _peers.Items.Add(row);
                    _rows[peer.InstanceId] = row;
                }

                row.Text = peer.Name;
                row.SubItems[1].Text = peer.Address + ":" + peer.Port.ToString(CultureInfo.InvariantCulture);
                row.SubItems[2].Text = peer.AppVersion;
                row.SubItems[3].Text = peer.CapabilityText;
                row.SubItems[4].Text = DescribeAge(peer.Age(DateTimeOffset.UtcNow));
                row.SubItems[5].Text = peer.AnnounceCount.ToString(CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            _peers.EndUpdate();
        }
    }

    private void UpdateStatus()
    {
        var service = _service;
        if (service is null)
        {
            _status.Text = "Parado. Nenhum socket aberto e nenhum anúncio sendo enviado."
                           + (_settings.HasConsent ? string.Empty : " O aviso de consentimento aparece ao ligar.");
            _status.ForeColor = SystemColors.ControlText;
            return;
        }

        var stats = service.Stats;
        string text = "Ativo em UDP " + service.Port.ToString(CultureInfo.InvariantCulture)
                      + " · enviados " + stats.Sent.ToString(CultureInfo.InvariantCulture)
                      + " · recebidos " + stats.Received.ToString(CultureInfo.InvariantCulture)
                      + " · inválidos " + stats.Invalid.ToString(CultureInfo.InvariantCulture)
                      + " · recusados " + stats.Rejected.ToString(CultureInfo.InvariantCulture)
                      + " · pares " + stats.Peers.ToString(CultureInfo.InvariantCulture)
                      + (stats.OwnEcho > 0 ? " · eco próprio " + stats.OwnEcho.ToString(CultureInfo.InvariantCulture) : string.Empty);

        var targets = service.Targets;
        text += targets.Count == 0
            ? "\r\nDestinos: nenhum (só ouvindo)."
            : "\r\nDestinos: " + string.Join(", ", targets.Select(endpoint => endpoint.ToString()));

        if (stats.LastError is { Length: > 0 } error) text += "\r\nÚltimo erro: " + error;

        _status.Text = text;
        _status.ForeColor = stats.LastError is { Length: > 0 } ? Color.Firebrick : Color.DarkGreen;
    }

    private void CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(BuildDiagnosticsJson());
            MessageBox.Show(this, "Diagnóstico copiado para a área de transferência.", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Não foi possível copiar o diagnóstico: " + ex.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string BuildDiagnosticsJson()
    {
        var (major, minor) = AppVersionParts();
        var options = _service?.Options ?? new DiscoveryOptions
        {
            DeviceName = Environment.MachineName,
            AppMajor = major,
            AppMinor = minor,
        };

        return ConnectJson.Diagnostics(
            AppInfo.Version,
            options,
            _service?.IsRunning ?? false,
            DiscoveryNet.EnumerateInterfaces(),
            _service?.SnapshotPeers() ?? [],
            _service?.Stats ?? new DiscoveryStats(),
            _settings,
            DateTimeOffset.UtcNow,
            _service?.Targets);
    }

    private void OpenLog()
    {
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);
            if (!File.Exists(ConnectPaths.LogPath))
            {
                MessageBox.Show(this, "O log do Connect ainda não existe.", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = ConnectPaths.LogPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Não foi possível abrir o log: " + ex.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SetEnabledBox(bool enabled)
    {
        _updating = true;
        try
        {
            _enableBox.Checked = enabled;
        }
        finally
        {
            _updating = false;
        }
    }

    private static (ushort Major, ushort Minor) AppVersionParts()
    {
        var parts = AppInfo.Version.Split('.');
        ushort major = parts.Length > 0 && ushort.TryParse(parts[0], out var parsedMajor) ? parsedMajor : (ushort)1;
        ushort minor = parts.Length > 1 && ushort.TryParse(parts[1], out var parsedMinor) ? parsedMinor : (ushort)0;
        return (major, minor);
    }

    private static string DescribeAge(TimeSpan age)
    {
        if (age < TimeSpan.FromSeconds(2)) return "agora";
        if (age < TimeSpan.FromMinutes(1)) return Math.Round(age.TotalSeconds) + " s";
        return Math.Round(age.TotalMinutes) + " min";
    }

    /// <summary>Linha da lista de interfaces; guarda o objeto para não depender do texto exibido.</summary>
    private sealed class InterfaceRow(DiscoveryInterface card)
    {
        public DiscoveryInterface Interface { get; } = card;

        public string Name => Interface.Name;

        public override string ToString() => Interface.Display;
    }
}
