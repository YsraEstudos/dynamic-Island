using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Resultado de abrir uma sessão (canal ou motivo da recusa).</summary>
internal sealed record SecureChannelResult(SecureChannel? Channel, string? Error)
{
    public bool Ok => Channel is not null;
}

/// <summary>
/// Sessão autenticada do Connect: TLS com o certificado da identidade, validação por pin do SPKI
/// (nunca <c>return true</c> incondicional) e, por cima, o <see cref="ConnectSession"/>, que faz o
/// handshake assinado, o SAS e o pareamento. O TLS protege o transporte; o handshake prova posse da
/// chave das duas identidades — uma sessão só é aceita quando os dois batem.
/// </summary>
internal sealed class SecureChannel : IPeerTransport, IBulkTransport, IAsyncDisposable
{
    public const string TlsTargetHost = "guardion-connect";

    private readonly TcpClient _tcp;
    private readonly SslStream _tls;
    private readonly ConnectSession _session;
    private bool _disposed;

    private SecureChannel(TcpClient tcp, SslStream tls, ConnectSession session)
    {
        _tcp = tcp;
        _tls = tls;
        _session = session;
    }

    public ConnectSession Session => _session;

    public string RemoteId => _session.RemoteId;

    public string RemoteName => _session.RemoteName;

    public string RemoteFingerprint => _session.RemoteFingerprint;

    public string RemoteAddress => _session.RemoteAddress;

    /// <summary>Código de 6 dígitos desta sessão; nulo quando o par já está pinado.</summary>
    public string? PairingSas => _session.PairingSas;

    public bool IsPaired => _session.IsPaired;

    public bool PairingAllowed => _session.PairingAllowed;

    public byte NegotiatedMinor => _session.NegotiatedMinor;

    /// <summary>Abre a sessão como cliente. <paramref name="expectedPeerId"/> nulo só vale em pareamento.</summary>
    public static async Task<SecureChannelResult> ConnectAsync(
        string host,
        int port,
        ConnectIdentity identity,
        PeerStore peers,
        string? expectedPeerId,
        bool pairingAllowed,
        TimeSpan timeout,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(peers);

        var tcp = new TcpClient { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);

        string? validationError = null;
        string? tlsPeerId = null;

        try
        {
            await tcp.ConnectAsync(NormalizeHost(host), port, deadline.Token).ConfigureAwait(false);

            var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = TlsTargetHost,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        bool accepted = ValidateServerCertificate(certificate, expectedPeerId, pairingAllowed,
                            out string? peerId, out string? error);
                        tlsPeerId = peerId;
                        validationError = error;
                        return accepted;
                    },
                }, deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                await tls.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var session = new ConnectSession(tls, identity, peers, isClient: true, pairingAllowed, DescribeEndpoint(tcp), tlsPeerId);
            var handshake = await session.HandshakeAsync(deadline.Token).ConfigureAwait(false);
            if (!handshake.Ok)
            {
                session.Dispose();
                await tls.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
                return new SecureChannelResult(null, handshake.Error);
            }

            return new SecureChannelResult(new SecureChannel(tcp, tls, session), null);
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException)
        {
            tcp.Dispose();
            return new SecureChannelResult(null, DescribeFailure(ex, validationError));
        }
    }

    /// <summary>Aceita uma conexão. Sem pin e sem janela de pareamento, recusa antes de qualquer payload.</summary>
    public static async Task<SecureChannelResult> AcceptAsync(
        TcpClient tcp,
        ConnectIdentity identity,
        PeerStore peers,
        bool pairingWindowOpen,
        TimeSpan timeout,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tcp);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(peers);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);

        var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Não autenticamos por certificado de cliente; quem insiste em mandar um é recusado.
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is null,
            }, deadline.Token).ConfigureAwait(false);

            var session = new ConnectSession(tls, identity, peers, isClient: false, pairingWindowOpen, DescribeEndpoint(tcp));
            var handshake = await session.HandshakeAsync(deadline.Token).ConfigureAwait(false);
            if (!handshake.Ok)
            {
                session.Dispose();
                await tls.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
                return new SecureChannelResult(null, handshake.Error);
            }

            return new SecureChannelResult(new SecureChannel(tcp, tls, session), null);
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            return new SecureChannelResult(null, DescribeFailure(ex, null));
        }
        catch (CryptographicException ex)
        {
            // Schannel recusa chave efêmera para servir TLS (ambiente sem keystore).
            await tls.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            return new SecureChannelResult(null, "TLS servidor indisponível: " + ex.Message);
        }
    }

    public Task<PairingOutcome> PairAsync(bool accept, CancellationToken token) => _session.PairAsync(accept, token);

    public ValueTask WriteBulkAsync(ReadOnlyMemory<byte> data, CancellationToken token) =>
        ((IBulkTransport)_session).WriteBulkAsync(data, token);

    public ValueTask WriteBulkEndAsync(CancellationToken token) =>
        ((IBulkTransport)_session).WriteBulkEndAsync(token);

    public ValueTask<byte[]?> ReadBulkAsync(CancellationToken token) =>
        ((IBulkTransport)_session).ReadBulkAsync(token);

    public Task SendAsync(string kind, string? payloadJson, CancellationToken token) =>
        _session.SendAsync(kind, payloadJson, token);

    public Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token) =>
        _session.ReceiveAsync(token);

    /// <summary>Revoga o par e avisa o outro lado; a sessão é encerrada de qualquer forma.</summary>
    public async Task<bool> RevokeAsync(CancellationToken token)
    {
        bool removed = _session.Revoke();
        try
        {
            await _session.SendAsync(ConnectKinds.Revoke, null, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // A revogação local vale mesmo se o aviso não chegar.
        }

        await DisposeAsync().ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Valida o certificado do servidor pelo SPKI: com pin, tem que ser exatamente aquele; sem pin, só
    /// dentro da janela de pareamento (e o SAS decide). Nunca aceita certificado nulo.
    /// </summary>
    internal static bool ValidateServerCertificate(
        X509Certificate? certificate,
        string? expectedPeerId,
        bool pairingAllowed,
        out string? peerId,
        out string? error)
    {
        peerId = null;
        error = null;

        if (certificate is null)
        {
            error = "servidor sem certificado";
            return false;
        }

        X509Certificate2? owned = null;
        try
        {
            var instance = certificate as X509Certificate2
                           ?? (owned = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()));

            var spki = instance.PublicKey.ExportSubjectPublicKeyInfo();
            peerId = ConnectIdentity.ComputeId(spki);

            if (expectedPeerId is not null)
            {
                if (string.Equals(peerId, expectedPeerId, StringComparison.OrdinalIgnoreCase)) return true;
                error = "certificado do servidor não corresponde ao par esperado";
                return false;
            }

            if (pairingAllowed) return true;

            error = "certificado desconhecido fora da janela de pareamento";
            return false;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
        {
            error = "certificado do servidor ilegível: " + ex.Message;
            return false;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Converte <c>::ffff:a.b.c.d</c> (IPv4 mapeado em IPv6) para <c>a.b.c.d</c>. Sem isso, o endereço
    /// gravado no pareamento faz a reconexão tentar IPv6 num serviço que escuta IPv4 — e o link fica
    /// "reconectando" para sempre.
    /// </summary>
    internal static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return host;

        string trimmed = host.Trim().TrimStart('[').TrimEnd(']');
        if (System.Net.IPAddress.TryParse(trimmed, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return address.ToString();
        }

        return trimmed;
    }

    private static string DescribeEndpoint(TcpClient tcp)
    {
        try
        {
            var remote = tcp.Client.RemoteEndPoint as System.Net.IPEndPoint;
            return remote is null ? "?" : NormalizeHost(remote.Address.ToString());
        }
        catch (ObjectDisposedException)
        {
            return "?";
        }
    }

    private static string DescribeFailure(Exception exception, string? validationError)
    {
        if (validationError is not null) return validationError;

        return exception switch
        {
            OperationCanceledException => "tempo esgotado",
            AuthenticationException auth => "TLS recusado: " + Flatten(auth),
            SocketException socket => "rede: " + socket.Message,
            _ => Flatten(exception),
        };
    }

    /// <summary>Mensagens encadeadas (o TLS do Windows esconde a causa real na exceção interna).</summary>
    private static string Flatten(Exception exception)
    {
        var text = new StringBuilder(exception.Message);
        var current = exception.InnerException;
        for (int depth = 0; depth < 3 && current is not null; depth++)
        {
            text.Append(" <- ").Append(current.Message);
            current = current.InnerException;
        }

        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _session.Dispose();
        try
        {
            await _tls.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Já fechado.
        }

        _tcp.Dispose();
    }

    /// <summary>Fecha a sessão de forma síncrona (atalho para chamador sem async, como a UI).</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
