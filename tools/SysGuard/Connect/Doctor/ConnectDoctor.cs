using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Resultado de uma verificação do diagnóstico do Connect.</summary>
internal sealed record DoctorEntry(string Area, DoctorStatus Status, string Detail)
{
    public string StatusText => Status switch
    {
        DoctorStatus.Ok => "OK",
        DoctorStatus.Warning => "AVISO",
        DoctorStatus.Failure => "FALHA",
        _ => "SKIP",
    };
}

internal enum DoctorStatus
{
    Ok,
    Warning,
    Failure,
    Skip,
}

/// <summary>
/// Diagnóstico do Connect: responde "por que meu outro PC não aparece?" sem abrir a janela. Verifica
/// pasta de dados, identidade/keystore, portas TCP e UDP, pares pinados e as opções gravadas. Não altera
/// nada: a porta é testada com bind e liberada na hora.
/// </summary>
internal static class ConnectDoctor
{
    public static IReadOnlyList<DoctorEntry> Probe(ConnectSettings? settings = null, string? dataDirectory = null)
    {
        var entries = new List<DoctorEntry>();
        settings ??= new ConnectSettings();
        string directory = dataDirectory ?? ConnectPaths.Root;

        entries.Add(ProbeDirectory(directory));
        entries.Add(ProbeIdentity());
        entries.Add(ProbeTcp(ConnectAgent.DefaultServicePort));
        entries.Add(ProbeUdp(DiscoveryOptions.DefaultPort));
        entries.Add(ProbePeers());
        entries.Add(ProbeSettings(settings));
        entries.Add(ProbeVersion());
        return entries;
    }

    public static string Format(IReadOnlyList<DoctorEntry> entries, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var builder = new StringBuilder();
        builder.AppendLine("Guardion Connect — diagnóstico (" + (now ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm") + ")");
        builder.AppendLine(new string('-', 64));

        foreach (var entry in entries)
        {
            builder.Append(entry.StatusText.PadRight(6));
            builder.Append(entry.Area.PadRight(22));
            builder.AppendLine(entry.Detail);
        }

        int failures = entries.Count(entry => entry.Status == DoctorStatus.Failure);
        builder.AppendLine(new string('-', 64));
        builder.AppendLine(failures == 0
            ? "Tudo pronto para o Connect. Pendências acima (se houver) são só avisos."
            : failures + " item(ns) impedem o Connect de funcionar; veja a lista acima.");

        return builder.ToString();
    }

    public static bool IsHealthy(IReadOnlyList<DoctorEntry> entries) =>
        entries.All(entry => entry.Status != DoctorStatus.Failure);

    internal static DoctorEntry ProbeDirectoryForTest(string directory) => ProbeDirectory(directory);

    private static DoctorEntry ProbeDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".doctor-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new DoctorEntry("pasta de dados", DoctorStatus.Ok, directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new DoctorEntry("pasta de dados", DoctorStatus.Failure, directory + " — " + ex.Message);
        }
    }

    private static DoctorEntry ProbeIdentity()
    {
        try
        {
            var store = new IdentityStore();
            using var identity = store.TryLoad(out var error);
            if (identity is null)
                return new DoctorEntry("identidade", DoctorStatus.Warning, "ainda não criada (o agente cria no primeiro uso): " + error);

            string detail = identity.Id[..16] + "… (TLS servidor: " + (identity.CanServeTls ? "sim" : "não — keystore indisponível") + ")";
            return new DoctorEntry("identidade", identity.CanServeTls ? DoctorStatus.Ok : DoctorStatus.Warning, detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            return new DoctorEntry("identidade", DoctorStatus.Failure, ex.Message);
        }
    }

    private static DoctorEntry ProbeTcp(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return new DoctorEntry("porta TCP", DoctorStatus.Ok, port + " livre (o agente vai escutar aqui)");
        }
        catch (SocketException ex)
        {
            return new DoctorEntry("porta TCP", DoctorStatus.Warning, port + " em uso: " + ex.SocketErrorCode);
        }
    }

    private static DoctorEntry ProbeUdp(int port)
    {
        try
        {
            using var client = new UdpClient(port) { EnableBroadcast = true };
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            return new DoctorEntry("porta UDP", DoctorStatus.Ok, port + " livre (descoberta)");
        }
        catch (SocketException ex)
        {
            return new DoctorEntry("porta UDP", DoctorStatus.Warning, port + " indisponível: " + ex.SocketErrorCode);
        }
    }

    private static DoctorEntry ProbePeers()
    {
        try
        {
            var store = new PeerStore();
            var peers = store.All();
            if (peers.Count == 0)
                return new DoctorEntry("pares", DoctorStatus.Warning, "nenhum par pinado — pareie os dois lados antes de tudo");

            int input = peers.Count(peer => peer.Authorizations.Input);
            int clipboard = peers.Count(peer => peer.Authorizations.Clipboard);
            int files = peers.Count(peer => peer.Authorizations.FileReceive || peer.Authorizations.FileSend);

            return new DoctorEntry("pares", DoctorStatus.Ok,
                peers.Count + " pinado(s); input " + input + ", clipboard " + clipboard + ", arquivos " + files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DoctorEntry("pares", DoctorStatus.Failure, ex.Message);
        }
    }

    private static DoctorEntry ProbeSettings(ConnectSettings settings)
    {
        try
        {
            string detail = "clipboard " + (settings.ClipboardEnabled ? "ligado" : "desligado")
                            + ", controle remoto " + (settings.InputEnabled ? "ligado" : "desligado")
                            + ", receber arquivos " + (settings.AutoReceiveFiles ? "ligado" : "desligado")
                            + ", descoberta " + (settings.UseDnsSd ? "DNS-SD" : "broadcast");

            bool anyOn = settings.ClipboardEnabled || settings.InputEnabled || settings.AutoReceiveFiles;
            return new DoctorEntry("opções", anyOn ? DoctorStatus.Ok : DoctorStatus.Warning, detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new DoctorEntry("opções", DoctorStatus.Failure, ex.Message);
        }
    }

    private static DoctorEntry ProbeVersion() =>
        new("versão", DoctorStatus.Ok, AppInfo.Version + " · " + Environment.OSVersion.VersionString);
}
