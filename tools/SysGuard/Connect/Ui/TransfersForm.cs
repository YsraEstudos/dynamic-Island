using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Janela de Transferências (Fase 4): lista o histórico, abre o arquivo ou a pasta e permite excluir o
/// registro — **sem apagar arquivo** por padrão. Não envia nem recebe nada: é só leitura do JSONL e
/// ações locais.
/// </summary>
internal sealed class TransfersForm : Form
{
    private const int MaxRows = 300;

    private readonly TransferHistoryStore _history;
    private readonly ListView _list;
    private readonly Label _status;
    private readonly Button _openFile;
    private readonly Button _openFolder;
    private readonly Button _remove;
    private readonly Button _clear;
    private readonly Button _refresh;
    private readonly Button _close;
    private readonly Dictionary<string, TransferRecord> _rows = new(StringComparer.OrdinalIgnoreCase);

    public TransfersForm(TransferHistoryStore? history = null, TimeSpan? autoCloseAfter = null)
    {
        _history = history ?? new TransferHistoryStore();
        DarkTheme.Attach(this);

        Text = "Guardion Connect — transferências";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(820, 460);
        Size = new Size(980, 560);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 44,
            Padding = new Padding(12, 10, 12, 4),
            Text = "Transferências deste computador\r\n"
                   + "O histórico guarda só metadados; excluir o registro não apaga o arquivo.",
        };

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
        };

        _list.Columns.Add("Direção", 90);
        _list.Columns.Add("Arquivo", 230);
        _list.Columns.Add("Tamanho", 90, HorizontalAlignment.Right);
        _list.Columns.Add("Estado", 100);
        _list.Columns.Add("Quando", 130);
        _list.Columns.Add("Caminho local", 300);
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => OpenFile();

        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 12, 4) };
        listHost.Controls.Add(_list);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 96, Padding = new Padding(12, 4, 12, 10) };
        _status = new Label
        {
            Dock = DockStyle.Top,
            Height = 34,
            Text = string.Empty,
        };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 40,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };

        _openFile = new Button { Text = "Abrir arquivo", Size = new Size(120, 30) };
        _openFile.Click += (_, _) => OpenFile();
        _openFolder = new Button { Text = "Abrir pasta", Size = new Size(110, 30) };
        _openFolder.Click += (_, _) => OpenFolder();
        _remove = new Button { Text = "Excluir registro", Size = new Size(130, 30) };
        _remove.Click += (_, _) => RemoveSelected();
        _clear = new Button { Text = "Limpar histórico", Size = new Size(130, 30) };
        _clear.Click += (_, _) => ClearHistory();
        _refresh = new Button { Text = "Atualizar", Size = new Size(100, 30) };
        _refresh.Click += (_, _) => Reload();
        _close = new Button { Text = "Fechar", Size = new Size(100, 30) };
        _close.Click += (_, _) => Close();

        buttons.Controls.Add(_openFile);
        buttons.Controls.Add(_openFolder);
        buttons.Controls.Add(_remove);
        buttons.Controls.Add(_clear);
        buttons.Controls.Add(_refresh);
        buttons.Controls.Add(_close);

        bottom.Controls.Add(buttons);
        bottom.Controls.Add(_status);

        Controls.Add(listHost);
        Controls.Add(bottom);
        Controls.Add(header);

        Reload();

        if (autoCloseAfter is { } delay)
        {
            var closer = new System.Windows.Forms.Timer
            {
                Interval = (int)Math.Clamp(delay.TotalMilliseconds, 200, 30_000),
            };
            closer.Tick += (_, _) =>
            {
                closer.Stop();
                Close();
            };
            closer.Start();
        }
    }

    public int RowCount => _list.Items.Count;

    private void Reload()
    {
        var records = _history.ReadRecent(MaxRows);

        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            _rows.Clear();

            foreach (var record in records.Reverse())
            {
                var row = new ListViewItem(record.Direction == TransferRecord.DirectionIncoming ? "recebido" : "enviado");
                row.SubItems.Add(record.FileName);
                row.SubItems.Add(FormatSize(record.Size));
                row.SubItems.Add(Translate(record.State));
                row.SubItems.Add((record.FinishedAtUtc ?? record.StartedAtUtc).ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture));
                row.SubItems.Add(record.LocalPath ?? string.Empty);

                if (record.ErrorCode is { Length: > 0 }) row.ToolTipText = "Erro: " + record.ErrorCode;
                row.Tag = record.TransferId;

                _list.Items.Add(row);
                _rows[record.TransferId] = record;
            }
        }
        finally
        {
            _list.EndUpdate();
        }

        _status.ForeColor = SystemColors.ControlText;
        _status.Text = records.Count == 0
            ? "Nenhuma transferência registrada (arquivo: " + _history.FilePath + ")."
            : records.Count + " registro(s). Histórico em " + _history.FilePath;

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool selected = _list.SelectedItems.Count > 0;
        var record = Selected();

        bool hasPath = record?.LocalPath is { Length: > 0 };
        _openFile.Enabled = selected && hasPath && File.Exists(record!.LocalPath);
        _openFolder.Enabled = selected && hasPath && File.Exists(record!.LocalPath);
        _remove.Enabled = selected;
    }

    private TransferRecord? Selected()
    {
        if (_list.SelectedItems.Count == 0) return null;

        string id = (string)_list.SelectedItems[0].Tag!;
        return _rows.TryGetValue(id, out var record) ? record : null;
    }

    private void OpenFile()
    {
        var record = Selected();
        if (record?.LocalPath is not { Length: > 0 } path) return;

        if (!File.Exists(path))
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "O arquivo não está mais no caminho registrado.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Não foi possível abrir o arquivo: " + ex.Message;
        }
    }

    private void OpenFolder()
    {
        var record = Selected();
        if (record?.LocalPath is not { Length: > 0 } path) return;

        try
        {
            string? folder = Path.GetDirectoryName(path);
            if (folder is null || !Directory.Exists(folder))
            {
                _status.ForeColor = Color.Firebrick;
                _status.Text = "A pasta do arquivo não existe mais.";
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Não foi possível abrir a pasta: " + ex.Message;
        }
    }

    private void RemoveSelected()
    {
        var record = Selected();
        if (record is null) return;

        var confirm = MessageBox.Show(this,
            "Excluir o registro de '" + record.FileName + "'?\n\nO arquivo em si não é apagado.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        if (!_history.Remove(record.TransferId, out bool removed))
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Não foi possível excluir o registro.";
            return;
        }

        _status.ForeColor = SystemColors.ControlText;
        _status.Text = removed ? "Registro excluído (o arquivo continua no disco)." : "O registro já não existia.";
        Reload();
    }

    private void ClearHistory()
    {
        var confirm = MessageBox.Show(this,
            "Limpar todo o histórico de transferências?\n\nOs arquivos não são apagados.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        bool ok = _history.Clear();
        _status.ForeColor = ok ? SystemColors.ControlText : Color.Firebrick;
        _status.Text = ok ? "Histórico limpo." : "Não foi possível limpar o histórico.";
        Reload();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1024 * 1024 => Math.Round(bytes / 1024d, 1).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        < 1024L * 1024 * 1024 => Math.Round(bytes / (1024d * 1024), 1).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => Math.Round(bytes / (1024d * 1024 * 1024), 2).ToString("0.##", CultureInfo.InvariantCulture) + " GB",
    };

    private static string Translate(string state) => state switch
    {
        "completed" => "concluído",
        "failed" => "falhou",
        "canceled" => "cancelado",
        "rejected" => "recusado",
        "running" => "em curso",
        "queued" => "na fila",
        _ => state,
    };
}
