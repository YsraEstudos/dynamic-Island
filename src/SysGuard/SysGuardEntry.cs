using System.Windows.Forms;
using SysGuard.Connect;

namespace SysGuard;

internal static class SysGuardEntry
{
    /// <summary>Flags que ligam um modo próprio do SysGuard (serviço, Connect, setup...). O hospedeiro chama <see cref="Run"/> quando qualquer um deles está presente; sem flag, o processo sobe como Dynamic Island normal.</summary>
    private static readonly string[] ModeFlags =
    [
        "--service", "--watchdog-service", "--connect-doctor", "--connect-preview", "--connect-agent",
        "--send", "--selftest", "--pipetest", "--setup", "--force-uninstall", "--status", "--uninstall",
    ];

    /// <summary>True quando os argumentos pedem um modo do SysGuard em vez da ilha.</summary>
    internal static bool HasMode(string[] args) =>
        ModeFlags.Any(flag => HasFlag(args, flag));

    internal static int Run(string[] args)
    {
        bool isService = HasFlag(args, "--service");
        bool isWatchdog = HasFlag(args, "--watchdog-service");

        try
        {
            // Cada processo grava no seu log para os dois serviços não disputarem o mesmo arquivo.
            Log.Init(isWatchdog ? AppInfo.WatchdogLogPath
                : isService ? AppInfo.ServiceLogPath
                : Path.Combine(Path.GetTempPath(), "SysGuard.log"));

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

            if (isWatchdog) return WatchdogHost.Run();
            if (isService) return ServiceHost.Run();

            // Sem ApplicationConfiguration.Initialize(): esta biblioteca é hospedada pelo Dynamic Island
            // (WPF já inicializa DPI/pump) e o gerador do WinForms só roda em projeto WinExe.

            // Guardion Connect (Fase 0/1): fluxo próprio, antes dos demais modos — `--connect-preview --selftest` é o
            // selftest do Connect, não o selftest geral. Não chama PipeClient nem GuardEngine e não
            // depende de a proteção estar instalada.
            // Diagnóstico do Connect: relatório de portas, identidade, pares e opções, sem abrir a ilha.
            if (HasFlag(args, "--connect-doctor")) return ConnectDoctorHost.Run(args);

            if (HasFlag(args, "--connect-preview")) return ConnectPreview.Run(args);

            // Agente do Connect: identidade, escuta TCP e janela de Dispositivos. Também isolado do
            // bloqueador: nenhum caminho de código para PipeClient/GuardEngine.
            if (HasFlag(args, "--connect-agent") || HasFlag(args, "--send")) return ConnectAgentHost.Run(args);

            if (HasFlag(args, "--selftest")) return SelfTest.Run();
            if (HasFlag(args, "--pipetest")) return RunPipeTest(silent: HasFlag(args, "--silent"));
            if (HasFlag(args, "--setup") || HasFlag(args, "--force-uninstall")) return SetupRunner.Run(args);
            if (HasFlag(args, "--status")) return RunStatus(silent: HasFlag(args, "--silent"));
            if (HasFlag(args, "--uninstall")) return RunUninstall(args, silent: HasFlag(args, "--silent"));

            return 2; // Sem flag de modo: quem chama é o hospedeiro (a ilha), que nem devia ter entrado aqui.
        }
        catch (Exception ex)
        {
            Log.Error("Falha fatal.", ex);
            if (!isService && !isWatchdog)
            {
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
            }

            return 1;
        }
    }

    /// <summary>True quando este exe (rodando de outro caminho) é diferente do exe instalado.</summary>
    internal static bool BinaryDiffersFromInstalled()
    {
        try
        {
            var current = Environment.ProcessPath;
            var installed = AppInfo.InstalledExePath;
            if (string.IsNullOrEmpty(current) || !File.Exists(installed)) return false;
            if (string.Equals(Path.GetFullPath(current), Path.GetFullPath(installed), StringComparison.OrdinalIgnoreCase))
                return false;

            return !SameContent(current, installed);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao comparar o exe atual com o instalado.", ex);
            return false;
        }
    }

    /// <summary>
    /// Versão do componente SysGuard instalado (component.dat), ou null quando o arquivo não existe
    /// (instalação legada, anterior ao carimbo) ou não pôde ser lido por qualquer motivo — inclusive
    /// ACL. Nunca lança: quem chama decide pelo null.
    /// </summary>
    internal static string? InstalledComponentVersion()
    {
        try
        {
            if (!File.Exists(AppInfo.ComponentPath)) return null;

            string version = File.ReadAllText(AppInfo.ComponentPath).Trim();
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ler a versão do componente instalado.", ex);
            return null;
        }
    }

    /// <summary>True quando o componente SysGuard instalado é mais antigo que o deste exe e pede refresh.</summary>
    internal static bool ComponentUpdatePending() =>
        AppInfo.ComponentIsNewer(InstalledComponentVersion(), AppInfo.ComponentVersion);

    internal static bool SameContent(string first, string second)
    {
        var firstInfo = new FileInfo(first);
        var secondInfo = new FileInfo(second);
        if (firstInfo.Length != secondInfo.Length) return false;

        using var firstStream = File.OpenRead(first);
        using var secondStream = File.OpenRead(second);
        var firstHash = System.Security.Cryptography.SHA256.HashData(firstStream);
        var secondHash = System.Security.Cryptography.SHA256.HashData(secondStream);
        return firstHash.AsSpan().SequenceEqual(secondHash);
    }

    /// <summary>
    /// Status para automação: 0 protegido e saudável, 5 protegido degradado, 3 desprotegido, 4 indisponível.
    /// O sufixo "VPN" (VPN/túnel ativo) não muda o código: as camadas foram aplicadas, mas o DNS dela
    /// pode escapar do filtro — fica no log e no aviso da bandeja (PC-17).
    /// </summary>
    private static int RunStatus(bool silent)
    {
        string response = PipeClient.Send("STATUS", 3000);
        bool vpn = response.Contains(" VPN", StringComparison.Ordinal);
        int code = response.StartsWith("OK PROTECTED DEGRADED", StringComparison.Ordinal) ? 5
            : response.StartsWith("OK PROTECTED", StringComparison.Ordinal) ? 0
            : response.StartsWith("OK UNPROTECTED", StringComparison.Ordinal) ? 3
            : 4;
        Log.Info("Status: " + response + " (código " + code + ").");
        if (vpn)
            Log.Info("Atenção: VPN/túnel ativo detectado; o filtro de DNS pode não valer para o tráfego dela.");
        if (!silent && (code != 0 || vpn))
        {
            string message = "Status: " + response;
            if (vpn) message += "\n\nHá VPN/túnel ativo neste computador: o bloqueio de rede pode não valer para o tráfego dela.";
            MessageBox.Show(message, AppInfo.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        return code;
    }

    /// <summary>Desinstalação via pipe (senha necessária), para automação/recuperação: 0 OK, 5 senha errada, 6 bloqueio, 7 indisponível.</summary>
    private static int RunUninstall(string[] args, bool silent)
    {
        string? password = SetupRunner.DecodeOption(args, "--password");
        if (password is null) return 5;

        string response = PipeClient.SendEncoded("UNINSTALL", 180000, password);
        int code = response == "OK" ? 0
            : response.StartsWith("ERR AUTH", StringComparison.Ordinal) ? 5
            : response.StartsWith("ERR LOCKOUT", StringComparison.Ordinal) ? 6
            : 7;
        Log.Info("Desinstalação: " + response + " (código " + code + ").");
        if (!silent)
        {
            MessageBox.Show(
                response == "OK" ? "Proteção removida." : "Não foi possível desinstalar: " + response,
                AppInfo.AppName,
                MessageBoxButtons.OK,
                response == "OK" ? MessageBoxIcon.Information : MessageBoxIcon.Error);
        }

        return code;
    }

    /// <summary>Diagnóstico sem instalar nada: valida o canal de controle (servidor + cliente).</summary>
    private static int RunPipeTest(bool silent)
    {
        string pipeName = "SysGuard.Probe." + Environment.ProcessId;
        using var server = new PipeServer(pipeName, request => request == "PING" ? "OK" : "ERR");
        server.Start();

        string response = string.Empty;
        for (int attempt = 0; attempt < 30 && response != "OK"; attempt++)
        {
            response = PipeClient.Send("PING", 1000, pipeName);
            if (response != "OK") Thread.Sleep(100);
        }

        bool ok = response == "OK";
        Log.Info(ok ? "Pipe test: OK." : "Pipe test: FALHOU; última resposta: " + response);
        if (!silent)
        {
            MessageBox.Show(
                ok ? "Canal de controle funcionando." : "Canal de controle falhou: " + response,
                AppInfo.AppName,
                MessageBoxButtons.OK,
                ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
        }

        return ok ? 0 : 1;
    }

    /// <summary>Espera o serviço responder ao PING (no logon ele pode estar começando).</summary>
    internal static bool WaitForService(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (PipeClient.Send("PING", 2000) == "OK") return true;
            Thread.Sleep(1000);
        }

        return false;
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
