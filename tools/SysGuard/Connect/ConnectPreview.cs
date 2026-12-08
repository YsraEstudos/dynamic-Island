using System.Net;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Modo <c>--connect-preview</c> (Fase 0): descoberta não autenticada em UDP, nada além disso. Roda no
/// mesmo exe do bloqueador, mas em fluxo próprio: não abre <c>PipeClient</c>, não fala com o serviço e
/// não tem caminho de código para LOCK/UNLOCK. Um bug aqui não muda o estado da proteção.
///
/// Uso:
///   <c>--connect-preview</c>                          abre a janela da prévia
///   <c>--connect-preview --enable | --disable</c>      liga/desliga a flag em HKCU (consentimento)
///   <c>--connect-preview --selftest</c>                checks de codec, sub-rede, HKCU e socket loopback
///   <c>--connect-preview --smoke-ui [--seconds N]</c>  abre a janela e fecha sozinha (build.ps1)
///   <c>--connect-preview --seconds N [--json arq]</c>  roda sem janela e exporta o diagnóstico
///                                                      (--target ip:porta, --port, --interface,
///                                                       --consent, --broadcast)
/// </summary>
internal static class ConnectPreview
{
    public const string ModeFlag = "--connect-preview";

    public const int ExitOk = 0;
    public const int ExitFailure = 1;

    /// <summary>A prévia está desligada (ou sem consentimento) e o modo sem janela não pode anunciar.</summary>
    public const int ExitDisabled = 10;

    public static int Run(string[] args)
    {
        ConnectLog.Init(ConnectPaths.LogPath);
        var settings = new ConnectSettings();
        ConnectLog.Info($"Connect: modo prévia iniciado (SysGuard {AppInfo.Version}); {settings.Describe()}.");

        if (HasFlag(args, "--selftest")) return RunSelfTest();
        if (HasFlag(args, "--identity")) return ShowIdentity();
        if (HasFlag(args, "--peers")) return ShowPeers();
        if (HasFlag(args, "--enable")) return Enable(settings);
        if (HasFlag(args, "--disable")) return Disable(settings);
        if (HasFlag(args, "--smoke-ui")) return RunSmokeUi(settings, GetInt(args, "--seconds", 2));
        if (HasFlag(args, "--headless") || HasOption(args, "--json") || HasOption(args, "--seconds"))
            return RunHeadless(args, settings);

        return RunWindow(settings);
    }

    private static int RunWindow(ConnectSettings settings)
    {
        using var form = new DiscoveryPreviewForm(settings);
        Application.Run(form);
        ConnectLog.Info("Connect: janela da prévia fechada.");
        return ExitOk;
    }

    private static int RunSmokeUi(ConnectSettings settings, int seconds)
    {
        try
        {
            using var form = new DiscoveryPreviewForm(
                settings,
                startDiscovery: false,
                autoCloseAfter: TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 10)));

            Application.Run(form);
            Write("Connect: smoke da UI OK (janela construída e fechada).");
            return ExitOk;
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: smoke da UI falhou.", ex);
            Write("Connect: smoke da UI falhou: " + ex.Message);
            return ExitFailure;
        }
    }

    /// <summary>Mostra o ID e o fingerprint desta instalação (o que o usuário confere no outro dispositivo).</summary>
    private static int ShowIdentity()
    {
        var store = new IdentityStore();
        var identity = store.LoadOrCreate(out bool created, out var error);
        if (identity is null)
        {
            Write("Não foi possível obter a identidade: " + error);
            return ExitFailure;
        }

        try
        {
            Write("Identidade do Guardion Connect em " + store.Directory + " (" + (created ? "criada agora" : "carregada") + ").");
            Write("ID (SHA-256 do SPKI): " + identity.Id);
            Write("Fingerprint: " + identity.Fingerprint);
            Write("TLS servidor: " + (identity.CanServeTls
                ? "sim (chave no keystore do usuário)"
                : "não (chave efêmera: sem keystore, o Schannel não serve TLS)"));
            if (error is not null) Write("Aviso: " + error);
            return ExitOk;
        }
        finally
        {
            identity.Dispose();
        }
    }

    /// <summary>Lista os pares pinados (sem conteúdo sensível: nome, fingerprint e data).</summary>
    private static int ShowPeers()
    {
        var peers = new PeerStore();
        Write("Pares pinados: " + peers.Count + " (" + peers.FilePath + ").");
        foreach (var peer in peers.All())
        {
            Write($"  {peer.DisplayName} — {peer.Fingerprint} — pareado em {peer.PairedAtUtc:yyyy-MM-dd HH:mm} UTC");
        }

        return ExitOk;
    }

    private static int Enable(ConnectSettings settings)    {
        bool ok = settings.GrantConsentAndEnable();
        Write(ok
            ? "Prévia do Guardion Connect ligada (consentimento v1 gravado em HKCU). Abra pelo menu da bandeja."
            : "Não foi possível gravar a preferência em HKCU; a prévia continua desligada.");
        return ok ? ExitOk : ExitFailure;
    }

    private static int Disable(ConnectSettings settings)
    {
        bool ok = settings.Disable();
        Write(ok
            ? "Prévia do Guardion Connect desligada (o consentimento em HKCU foi mantido)."
            : "Não foi possível gravar a preferência em HKCU.");
        return ok ? ExitOk : ExitFailure;
    }

    private static int RunSelfTest()
    {
        int failures = 0;

        void Check(string name, Func<bool> test)
        {
            try
            {
                bool ok = test();
                ConnectLog.Info((ok ? "OK   " : "FAIL ") + name);
                Write((ok ? "OK   " : "FAIL ") + name);
                if (!ok) failures++;
            }
            catch (Exception ex)
            {
                failures++;
                ConnectLog.Error("FAIL " + name, ex);
                Write("FAIL " + name + " :: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        ConnectSelfTest.RunChecks(Check);

        Write(failures == 0
            ? "Connect selftest OK."
            : $"Connect selftest FALHOU ({failures} falha(s)). Veja {ConnectPaths.LogPath}.");
        return failures == 0 ? ExitOk : ExitFailure;
    }

    private static int RunHeadless(string[] args, ConnectSettings settings)
    {
        int seconds = Math.Clamp(GetInt(args, "--seconds", 10), 1, 600);
        bool consentGiven = HasFlag(args, "--consent");

        if (!settings.HasConsent && !consentGiven)
        {
            Write("A prévia não tem consentimento registrado. Rode '--connect-preview --enable' "
                  + "ou acrescente --consent para autorizar só esta execução.");
            return ExitDisabled;
        }

        if (!settings.PreviewEnabled && !consentGiven)
        {
            Write("A prévia está desligada. Rode '--connect-preview --enable' ou acrescente --consent.");
            return ExitDisabled;
        }

        if (consentGiven)
        {
            // Best-effort: registra para as próximas execuções. Em ambiente com HKCU somente leitura
            // (sandbox) a autorização vale só para esta execução, que é o que --consent significa.
            if (!settings.HasConsent) settings.GrantConsentAndEnable();
            else if (!settings.PreviewEnabled) settings.SetPreviewEnabled(true);
        }

        var targets = GetOptions(args, "--target");
        var filters = GetOptions(args, "--interface");
        var extraTargets = new List<IPEndPoint>();
        foreach (var target in targets)
        {
            if (!IPEndPoint.TryParse(target, out var endpoint))
            {
                Write("Destino inválido (use ip:porta): " + target);
                return ExitFailure;
            }

            extraTargets.Add(endpoint);
        }

        int port = Math.Clamp(GetInt(args, "--port", DiscoveryOptions.DefaultPort), 1, 65535);
        var (major, minor) = AppVersionParts();
        bool loopbackTarget = extraTargets.Any(endpoint => IPAddress.IsLoopback(endpoint.Address));

        var options = new DiscoveryOptions
        {
            Port = port,
            DeviceName = GetOption(args, "--name") ?? Environment.MachineName,
            AppMajor = major,
            AppMinor = minor,
            InterfaceFilters = filters,
            // Com --target explícito o padrão é não inundar a LAN; --broadcast força as duas coisas.
            SendToInterfaceBroadcast = HasFlag(args, "--broadcast") || extraTargets.Count == 0,
            ExtraTargets = extraTargets,
            AllowLoopback = HasFlag(args, "--allow-loopback") || loopbackTarget,
        };

        using var service = new DiscoveryService(options);
        if (!service.Start(out var startError))
        {
            Write("Falha ao iniciar a descoberta: " + startError);
            return ExitFailure;
        }

        Write($"Descoberta ativa por {seconds}s em UDP {options.Port}"
              + (service.Targets.Count == 0
                  ? " (sem destino: só ouvindo)."
                  : " -> " + string.Join(", ", service.Targets) + "."));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline) Thread.Sleep(200);

        var peers = service.SnapshotPeers();
        var stats = service.Stats;
        string json = ConnectJson.Diagnostics(
            AppInfo.Version,
            options,
            service.IsRunning,
            DiscoveryNet.EnumerateInterfaces(),
            peers,
            stats,
            settings,
            DateTimeOffset.UtcNow,
            service.Targets);

        string? jsonPath = GetOption(args, "--json");
        if (jsonPath is null)
        {
            Console.WriteLine(json);
        }
        else
        {
            string? writeError = ConnectJson.TryWriteFile(jsonPath, json);
            if (writeError is not null)
            {
                Write("Não foi possível gravar o JSON em " + jsonPath + ": " + writeError);
                return ExitFailure;
            }

            Write("Diagnóstico gravado em " + jsonPath + ".");
        }

        Write($"Enviados {stats.Sent}, recebidos {stats.Received}, inválidos {stats.Invalid}, "
              + $"recusados {stats.Rejected}, pares {peers.Count}.");
        foreach (var peer in peers)
        {
            Write($"  par: {peer.Name} em {peer.Address}:{peer.Port} (app {peer.AppVersion}, {peer.CapabilityText})");
        }

        return ExitOk;
    }

    private static (ushort Major, ushort Minor) AppVersionParts()
    {
        var parts = AppInfo.Version.Split('.');
        ushort major = parts.Length > 0 && ushort.TryParse(parts[0], out var parsedMajor) ? parsedMajor : (ushort)1;
        ushort minor = parts.Length > 1 && ushort.TryParse(parts[1], out var parsedMinor) ? parsedMinor : (ushort)0;
        return (major, minor);
    }

    /// <summary>Saída de modo sem janela: stdout é só conveniência (WinExe pode não ter console).</summary>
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

    private static bool HasOption(string[] args, string option) => GetOption(args, option) is not null;

    private static string? GetOption(string[] args, string option)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1].StartsWith("--", StringComparison.Ordinal) ? null : args[index + 1];
            }
        }

        return null;
    }

    private static List<string> GetOptions(string[] args, string option)
    {
        var values = new List<string>();
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (!string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase)) continue;
            if (args[index + 1].StartsWith("--", StringComparison.Ordinal)) continue;
            values.Add(args[index + 1]);
        }

        return values;
    }

    private static int GetInt(string[] args, string option, int fallback) =>
        GetOption(args, option) is { } text && int.TryParse(text, out int value) ? value : fallback;
}
