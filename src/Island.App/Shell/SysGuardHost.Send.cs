using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WinForms = System.Windows.Forms;
using SysGuard.Connect;

namespace Island.App.Shell;

/// <summary>
/// Envio para o outro PC a partir da ilha (setor "Enviar para outro PC" do orbit de arquivos):
/// reutiliza a janela de Dispositivos e a fila de envio dela, na thread STA própria da janela.
/// </summary>
public sealed partial class SysGuardHost
{
    /// <summary>Enfileira os itens na janela de Dispositivos (abrindo-a se preciso) para enviar ao par pinado.</summary>
    public void SendPathsToPeer(IReadOnlyList<string> paths)
    {
        if (_disposed || !_enabled)
        {
            Notify("Guardion Connect", "O envio para outro PC está indisponível no momento.");
            return;
        }

        if (paths is null) return;
        var validPaths = paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (validPaths.Count == 0) return;

        try
        {
            lock (_formsLock)
            {
                if (_devicesForm is { IsDisposed: false } existing)
                {
                    existing.BeginInvoke(new Action(() =>
                    {
                        (existing as DevicesForm)?.QueueSendPaths(validPaths);
                        if (existing.WindowState == WinForms.FormWindowState.Minimized)
                            existing.WindowState = WinForms.FormWindowState.Normal;
                        existing.Activate();
                    }));
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // A janela fechou entre conferir e enfileirar: cai para o caminho de abertura abaixo.
            Serilog.Log.Warning(ex, "SysGuard: janela de Dispositivos fechou ao enfileirar envio");
        }

        // Sem janela aberta: OpenDevices roda InitLog/ConnectLog.Init/LoadIdentity com os mesmos
        // avisos de erro de hoje e constrói o DevicesForm já com os paths na fila.
        OpenDevices(validPaths);
    }
}
