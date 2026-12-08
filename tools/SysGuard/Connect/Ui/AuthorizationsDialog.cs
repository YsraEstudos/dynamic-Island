using System.Drawing;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Autorizações por par: cada capacidade nasce desligada e só o usuário liga. Parear não autoriza nada
/// (§5.2 do plano). O controle remoto exige, além daqui, que esta máquina aceite controle (opção
/// global na janela de Dispositivos).
/// </summary>
internal sealed class AuthorizationsDialog : Form
{
    private readonly CheckBox _input;
    private readonly CheckBox _clipboard;
    private readonly CheckBox _fileReceive;
    private readonly CheckBox _fileSend;

    public AuthorizationsDialog(string peerName, PeerAuthorizations current, bool inputEnabledGlobally)
    {
        ArgumentNullException.ThrowIfNull(current);
        Result = current;
        DarkTheme.Attach(this);

        Text = "Autorizações — " + peerName;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(460, 300);

        var header = new Label
        {
            AutoSize = false,
            Location = new Point(16, 14),
            Size = new Size(428, 46),
            Text = "O que este computador permite a '" + peerName + "'?\r\n"
                   + "Tudo começa desligado; mudar aqui não refaz o pareamento.",
        };

        _input = MakeCheckBox("Controle remoto (mouse e teclado)", current.Input, 70);
        _clipboard = MakeCheckBox("Clipboard (copiar e colar entre os dois)", current.Clipboard, 104);
        _fileReceive = MakeCheckBox("Enviar arquivos para este computador", current.FileReceive, 138);
        _fileSend = MakeCheckBox("Receber arquivos deste computador", current.FileSend, 172);

        if (!inputEnabledGlobally)
        {
            _input.Enabled = false;
            _input.Text += "  —  ligue \"Aceitar controle remoto\" primeiro";
        }

        var ok = new Button { Text = "Salvar", DialogResult = DialogResult.OK, Size = new Size(100, 30), Location = new Point(236, 258) };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Size = new Size(100, 30), Location = new Point(344, 258) };

        Controls.Add(header);
        Controls.Add(_input);
        Controls.Add(_clipboard);
        Controls.Add(_fileReceive);
        Controls.Add(_fileSend);
        Controls.Add(ok);
        Controls.Add(cancel);

        AcceptButton = ok;
        CancelButton = cancel;

        ok.Click += (_, _) =>
        {
            Result = new PeerAuthorizations(
                Input: _input.Checked && _input.Enabled,
                Clipboard: _clipboard.Checked,
                FileReceive: _fileReceive.Checked,
                FileSend: _fileSend.Checked);
        };
    }

    public PeerAuthorizations Result { get; private set; }

    private static CheckBox MakeCheckBox(string text, bool value, int top) => new()
    {
        Text = text,
        AutoSize = false,
        Location = new Point(16, top),
        Size = new Size(428, 26),
        Checked = value,
    };
}
