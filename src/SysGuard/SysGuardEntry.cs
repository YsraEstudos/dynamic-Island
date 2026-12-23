using System.Windows.Forms;
using SysGuard.Connect;

namespace SysGuard;

internal static class SysGuardEntry
{
    /// <summary>Flags que ligam um modo próprio do SysGuard (serviço, Connect, setup...). O hospedeiro chama <see cref="Run"/> quando qualquer um deles está presente; sem flag, o processo sobe como Dynamic Island normal.</summary>
    private static readonly string[] ModeFlags =
    [
        "--connect-doctor", "--connect-preview", "--connect-agent", "--send",
        "--remove-sysguard", "--setup", "--service", "--watchdog-service",
    ];

    /// <summary>True quando os argumentos pedem um modo do SysGuard em vez da ilha.</summary>
    internal static bool HasMode(string[] args) =>
        ModeFlags.Any(flag => HasFlag(args, flag));

    internal static int Run(string[] args)
    {
        // Modos do bloqueador removido, que serviços e atualizadores antigos ainda podem chamar: não fazem nada.
        // Em especial, --setup não limpa: a ilha precisa registrar o início automático antes (ela limpa ao abrir).
        if (HasFlag(args, "--service") || HasFlag(args, "--watchdog-service") || HasFlag(args, "--setup")) return 0;

        try
        {
            Log.Init(Path.Combine(Path.GetTempPath(), "SysGuard.log"));

            // Qualquer exceção não tratada (inclusive em thread de fundo) tem que virar log + arquivo,
            // senão o Windows mostra "exceção de software desconhecida" e não sobra rastro.
            AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
            {
                var exception = crash.ExceptionObject as Exception;
                Log.Error("Exceção não tratada (thread " + Environment.CurrentManagedThreadId + ").", exception);
                TryWriteCrashReport(exception);
            };
            Application.ThreadException += (_, uiCrash) =>
            {
                Log.Error("Exceção não tratada na thread de UI.", uiCrash.Exception);
                TryWriteCrashReport(uiCrash.Exception);
            };

            // Sem ApplicationConfiguration.Initialize(): esta biblioteca é hospedada pelo Dynamic Island
            // (WPF já inicializa DPI/pump) e o gerador do WinForms só roda em projeto WinExe.
            if (HasFlag(args, "--remove-sysguard")) return LegacySysGuardRemoval.Run();

            // Diagnóstico do Connect: relatório de portas, identidade, pares e opções, sem abrir a ilha.
            if (HasFlag(args, "--connect-doctor")) return ConnectDoctorHost.Run(args);

            // `--connect-preview --selftest` é o selftest do Connect.
            if (HasFlag(args, "--connect-preview")) return ConnectPreview.Run(args);

            // Agente do Connect: identidade, escuta TCP e janela de Dispositivos.
            if (HasFlag(args, "--connect-agent") || HasFlag(args, "--send")) return ConnectAgentHost.Run(args);

            return 2; // Sem flag de modo: quem chama é o hospedeiro (a ilha), que nem devia ter entrado aqui.
        }
        catch (Exception ex)
        {
            Log.Error("Falha fatal.", ex);
            try
            {
                MessageBox.Show(
                    "Ocorreu um erro inesperado.\n\n" + ex.Message,
                    AppInfo.AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch
            {
                // Sem interface disponível; o código de saída já indica a falha.
            }

            return 1;
        }
    }

    /// <summary>Grava o stack completo em %TEMP%\SysGuard-crash.log (o usuário/agente lê daqui).</summary>
    private static void TryWriteCrashReport(Exception? exception)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "SysGuard-crash.log");
            File.AppendAllText(path,
                DateTimeOffset.Now.ToString("O") + Environment.NewLine
                + (exception?.ToString() ?? "sem stack") + Environment.NewLine + new string('-', 60) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sem crash log não dá para fazer mais nada aqui.
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(arg => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase));
}
