using System.Diagnostics;
using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Modo <c>--connect-doctor</c>: roda o diagnóstico, grava o relatório em texto e abre para leitura.
/// Não precisa da ilha aberta nem de proteção instalada; não altera nada.
/// </summary>
internal static class ConnectDoctorHost
{
    public static int Run(string[] args)
    {
        try
        {
            ConnectLog.Init(ConnectPaths.LogPath);

            var entries = ConnectDoctor.Probe();
            string report = ConnectDoctor.Format(entries);

            string path = WriteReport(report);

            Write(report);
            Write("Relatório salvo em " + path);

            if (!HasFlag(args, "--no-open"))
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
                {
                    Write("Não foi possível abrir o relatório: " + ex.Message);
                }
            }

            return ConnectDoctor.IsHealthy(entries) ? 0 : 2;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: diagnóstico falhou.", ex);
            Write("Diagnóstico falhou: " + ex.Message);
            return 1;
        }
    }

    /// <summary>Grava em <c>%TEMP%</c> com carimbo de tempo e devolve o caminho.</summary>
    internal static string WriteReport(string report, string? directory = null, DateTimeOffset? now = null)
    {
        string folder = directory ?? Path.GetTempPath();
        Directory.CreateDirectory(folder);

        string name = "SysGuard-connect-doctor-" + (now ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss") + ".txt";
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static void Write(string text)
    {
        try
        {
            Console.WriteLine(text);
        }
        catch (IOException)
        {
            // Sem console anexado (app WinExe): o arquivo é a saída.
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));
}
