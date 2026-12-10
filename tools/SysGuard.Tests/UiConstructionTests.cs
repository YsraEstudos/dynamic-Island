namespace SysGuard.Tests;

using SysGuard.Connect;

/// <summary>
/// Constrói as janelas de verdade (sem mostrar). Pega exceção no construtor — campo esquecido, ordem de
/// inicialização do layout — que antes só aparecia na máquina do usuário, porque aqui a janela nunca era
/// criada (sem identidade no ambiente do agente).
/// </summary>
public sealed class UiConstructionTests
{
    [Fact]
    public void The_devices_window_builds_without_throwing()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            var peers = new PeerStore(directory);
            var settings = new ConnectSettings();

            using var form = new DevicesForm(settings, identity, peers);

            Assert.True(form.Controls.Count > 0, "a janela ficou sem controles");
            Assert.True(form.Text.Contains("dispositivos", StringComparison.OrdinalIgnoreCase));
            foreach (string label in new[] { "Controlar o outro PC", "Revogar", "Explorer:", "Verificar conexão...", "Abrir log" })
            {
                var button = Assert.Single(Descendants(form).OfType<System.Windows.Forms.Button>(), item =>
                    item.Text.StartsWith(label, StringComparison.Ordinal));
                Assert.True(button.Parent!.ClientRectangle.Contains(button.Bounds), $"{label} ficou fora do painel");
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_devices_window_queues_initial_paths_without_duplicates()
    {
        var directory = TestPaths.NewDirectory();
        var root = TestPaths.NewDirectory();
        try
        {
            string file = Path.Combine(root, "nota.txt"); File.WriteAllText(file, "oi");
            string folder = Path.Combine(root, "pasta"); Directory.CreateDirectory(folder);

            using var identity = ConnectIdentity.CreateNew();
            var peers = new PeerStore(directory);
            var settings = new ConnectSettings();

            // initialFile entra na fila; initialPaths acrescenta a pasta e ignora o arquivo repetido.
            using var form = new DevicesForm(settings, identity, peers, file, null, new[] { folder, file });

            var queued = Assert.IsType<List<string>>(typeof(DevicesForm)
                .GetField("_pendingSendPaths", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(form));
            Assert.Equal([file, folder], queued);
        }
        finally
        {
            TestPaths.TryDelete(directory);
            TestPaths.TryDelete(root);
        }
    }

    private static IEnumerable<System.Windows.Forms.Control> Descendants(System.Windows.Forms.Control root)
    {
        foreach (System.Windows.Forms.Control child in root.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    [Fact]
    public void The_transfers_window_builds_without_throwing()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var history = new TransferHistoryStore(directory);
            using var form = new TransfersForm(history);
            Assert.True(form.Controls.Count > 0);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
