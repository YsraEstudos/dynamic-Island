using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Modo <c>--connect-agent</c> (Fase 1): processo do Connect com a janela de Dispositivos — identidade,
/// agente TCP, janela de pareamento e lista de pares. Roda no mesmo exe do bloqueador, em fluxo
/// próprio, sem caminho de código para <c>PipeClient</c>/<c>GuardEngine</c>.
///
/// Uso:
///   <c>--connect-agent</c>                 abre a janela de Dispositivos
///   <c>--connect-agent --smoke-ui [--seconds N]</c>  abre e fecha sozinha (build.ps1)
///   <c>--connect-preview --identity</c>    mostra ID/fingerprint sem abrir janela
/// </summary>
internal static class ConnectAgentHost
{
    public const int ExitOk = 0;
    public const int ExitFailure = 1;

    public static int Run(string[] args)
    {
        ConnectLog.Init(ConnectPaths.LogPath);
        var settings = new ConnectSettings();
        ConnectLog.Info($"Connect: modo agente iniciado (SysGuard {AppInfo.Version}); {settings.Describe()}.");

        // Limpeza de início: staging velho não pode virar lixo permanente em Downloads.
        if (!HasFlag(args, "--no-cleanup"))
        {
            try
            {
                ConnectStartupCleanup.Run();
                ConnectStartupCleanup.CleanOutgoing(Path.Combine(ConnectPaths.Root, "outgoing"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: limpeza de início falhou: " + ex.Message);
            }
        }

        if (HasFlag(args, "--autostart")) ConnectLog.Info("Connect: iniciado pelo autostart do Windows.");

        // Autoverificação da janela: constrói a janela sem rede e sem mostrar. Pega exceção no construtor
        // (campo não inicializado, layout) que antes só aparecia na máquina do usuário.
        if (HasFlag(args, "--connect-ui-selfcheck")) return RunUiSelfCheck(settings);

        if (HasFlag(args, "--transfers"))
        {
            if (HasFlag(args, "--smoke-ui")) return RunSmokeTransfers(GetInt(args, "--seconds", 2));

            using var transfers = new TransfersForm();
            Application.Run(transfers);
            return ExitOk;
        }

        string? file = null;
        if (HasFlag(args, "--send"))
        {
            file = ValueOf(args, "--send");
            if (string.IsNullOrWhiteSpace(file) || (!File.Exists(file) && !Directory.Exists(file)))
            {
                Write("Connect: --send precisa de um arquivo ou pasta existente.");
                return ExitFailure;
            }
            file = Path.GetFullPath(file);
        }

        bool smoke = HasFlag(args, "--smoke-ui");
        bool autostart = HasFlag(args, "--autostart") && file is null;
        if (autostart && !smoke && !settings.HasConsent) return ExitOk;

        var activationName = ConnectActivationPipe.NameForCurrentSession();
        using var instance = new Mutex(initiallyOwned: false, @"Local\" + activationName);
        bool ownsInstance = false;
        if (!smoke)
        {
            try { ownsInstance = instance.WaitOne(0); }
            catch (AbandonedMutexException) { ownsInstance = true; }

            if (!ownsInstance)
            {
                if (autostart || ConnectActivationPipe.Send(activationName, file)) return ExitOk;
                Write("Connect: a instância ativa não respondeu ao pedido para abrir Dispositivos.");
                return ExitFailure;
            }
        }

        try
        {
            return RunInstance(args, settings, activationName, file, autostart, smoke);
        }
        finally
        {
            if (ownsInstance) instance.ReleaseMutex();
        }
    }

    private static int RunInstance(string[] args, ConnectSettings settings, string activationName,
        string? file, bool autostart, bool smoke)
    {
        var store = new IdentityStore();
        var identity = store.LoadOrCreate(out bool created, out var identityError);
        if (identity is null)
        {
            Write("Não foi possível obter a identidade: " + identityError);
            return ExitFailure;
        }

        try
        {
            if (created) ConnectLog.Info("Connect: identidade criada em " + store.Directory + ".");
            if (identityError is not null) Write("Aviso: " + identityError);

            var peers = new PeerStore();
            if (smoke) return RunSmokeUi(settings, identity, peers, GetInt(args, "--seconds", 2));

            using var agent = CreateAgent(settings, identity, peers);
            if (autostart && !agent.Start(out var startError))
            {
                Write("Connect: agente em segundo plano não iniciou: " + startError);
                return ExitFailure;
            }

            using var context = new ConnectDesktopContext(activationName, settings, identity, peers, agent, autostart, file);
            Application.Run(context);
            return ExitOk;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: falha no modo agente.", ex);
            Write("Falha no agente do Connect: " + ex.Message);
            return ExitFailure;
        }
        finally
        {
            identity.Dispose();
        }
    }

    private static int RunUiSelfCheck(ConnectSettings settings)
    {
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            var peers = new PeerStore(Path.Combine(Path.GetTempPath(), "sysguard-ui-selfcheck-" + Guid.NewGuid().ToString("N")[..8]));

            using var form = new DevicesForm(settings, identity, peers);
            int controls = form.Controls.Count;
            form.Dispose();

            if (controls == 0)
            {
                Write("Connect: a janela foi criada sem controles.");
                return ExitFailure;
            }

            Write("Connect: janela de Dispositivos construída OK (" + controls + " controles).");
            return ExitOk;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: autoverificação da janela falhou.", ex);
            Write("Connect: autoverificação da janela falhou: " + ex.GetType().Name + ": " + ex.Message);
            return ExitFailure;
        }
    }

    internal static ConnectAgent CreateAgent(ConnectSettings settings, ConnectIdentity identity, PeerStore peers,
        Func<int, ClipboardCapture?>? readClipboard = null) =>
        new(identity, peers, ConnectAgent.DefaultServicePort, KnownDownloads.Resolve(),
            offer => settings.AutoReceiveFiles && offer.Size <= IncomingTransfer.DefaultMaxBytes,
            new TransferHistoryStore(),
            () => new ClipboardPolicy { Enabled = settings.ClipboardEnabled },
            inputEnabled: () => settings.InputEnabled,
            useDnsSd: () => settings.UseDnsSd,
            discoveryEnabled: () => settings.HasConsent && settings.PreviewEnabled,
            readClipboard: readClipboard);

    /// <summary>Valor da opção (a palavra seguinte), ou null.</summary>
    private static string? ValueOf(string[] args, string flag)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], flag, StringComparison.OrdinalIgnoreCase)) return args[index + 1];
        }

        return null;
    }

    private static int RunSmokeTransfers(int seconds)
    {
        try
        {
            using var form = new TransfersForm(autoCloseAfter: TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 10)));
            Application.Run(form);
            Write("Connect: smoke da janela de Transferências OK.");
            return ExitOk;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: smoke da janela de Transferências falhou.", ex);
            Write("Connect: smoke da janela de Transferências falhou: " + ex.Message);
            return ExitFailure;
        }
    }

    private static int RunSmokeUi(ConnectSettings settings, ConnectIdentity identity, PeerStore peers, int seconds)
    {
        try
        {
            using var form = new DevicesForm(settings, identity, peers);
            using var closer = new System.Windows.Forms.Timer
            {
                Interval = (int)Math.Clamp(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 10)).TotalMilliseconds, 500, 30_000),
            };
            closer.Tick += (_, _) =>
            {
                closer.Stop();
                form.Close();
            };
            closer.Start();

            Application.Run(form);
            Write("Connect: smoke da janela de Dispositivos OK.");
            return ExitOk;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: smoke da janela de Dispositivos falhou.", ex);
            Write("Connect: smoke da janela de Dispositivos falhou: " + ex.Message);
            return ExitFailure;
        }
    }

    private static void Write(string message)
    {
        ConnectLog.Info(message);
        try
        {
            Console.WriteLine(message);
        }
        catch
        {
            // Sem console (executado pelo Explorer): o log acima já registrou.
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));

    private static int GetInt(string[] args, string option, int fallback)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[index + 1], out int value))
                return value;
        }

        return fallback;
    }
}
