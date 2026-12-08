using System.Drawing;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Confirmação do pareamento: mostra o código SAS e o fingerprint do outro dispositivo. O usuário só
/// aceita quando o código do outro lado é o mesmo — é essa comparação que impede um MITM de entrar no
/// meio. Fechar a janela (X, Esc) recusa.
/// </summary>
internal sealed class PairingDialog : Form
{
    public PairingDialog(string peerName, string fingerprint, string sasDisplay, string peerAddress)
    {
        DarkTheme.Attach(this);
        Text = "Parear dispositivo — Guardion Connect";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(560, 300);
        AutoScaleMode = AutoScaleMode.Dpi;

        var title = new Label
        {
            Text = "Confira se o código abaixo é o mesmo que aparece no outro dispositivo:",
            AutoSize = false,
            Location = new Point(16, 14),
            Size = new Size(528, 22),
        };

        var device = new Label
        {
            Text = peerName + "  (" + peerAddress + ")",
            Font = new Font(FontFamily.GenericSansSerif, 12f, FontStyle.Bold),
            AutoSize = false,
            Location = new Point(16, 42),
            Size = new Size(528, 26),
        };

        var sas = new Label
        {
            Text = sasDisplay,
            Font = new Font(FontFamily.GenericMonospace, 34f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
            Location = new Point(60, 78),
            Size = new Size(440, 78),
        };

        var hint = new Label
        {
            Text = "Se os códigos forem diferentes, há algo entre os dois dispositivos: recuse e tente de novo "
                   + "em uma rede confiável.",
            ForeColor = SystemColors.GrayText,
            AutoSize = false,
            Location = new Point(16, 164),
            Size = new Size(528, 34),
        };

        var fingerprintLabel = new Label
        {
            Text = "Fingerprint: " + fingerprint,
            ForeColor = SystemColors.GrayText,
            AutoSize = false,
            Location = new Point(16, 200),
            Size = new Size(528, 30),
        };

        var accept = new Button
        {
            Text = "O código é igual — parear",
            DialogResult = DialogResult.OK,
            Size = new Size(200, 32),
            Location = new Point(200, 244),
        };

        var reject = new Button
        {
            Text = "Não parear",
            DialogResult = DialogResult.Cancel,
            Size = new Size(120, 32),
            Location = new Point(412, 244),
        };

        Controls.Add(title);
        Controls.Add(device);
        Controls.Add(sas);
        Controls.Add(hint);
        Controls.Add(fingerprintLabel);
        Controls.Add(accept);
        Controls.Add(reject);

        AcceptButton = accept;
        CancelButton = reject;
    }

    /// <summary>True quando o usuário confirmou que os códigos são iguais.</summary>
    public bool Accepted { get; private set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        BringToFront();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Accepted = DialogResult == DialogResult.OK;
        base.OnFormClosing(e);
    }
}
