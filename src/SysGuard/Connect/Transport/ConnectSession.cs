using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Resultado do pareamento nesta sessão.</summary>
internal sealed record PairingOutcome(bool Success, bool Paired, string? Error);

/// <summary>
/// Protocolo da sessão (v1) sobre um stream já autenticado ou não: handshake com assinaturas, código
/// SAS, pareamento, envio/recepção de frames e a trava de "nenhum payload antes do pareamento".
///
/// Vive sem TLS de propósito: TLS autentica o transporte e o handshake autentica a identidade do app;
/// separar os dois permite exercitar toda a lógica de segurança (assinatura, SAS, pin, revogação) em
/// teste de loopback, e deixa o <see cref="SecureChannel"/> só com o empacotamento TLS.
/// </summary>
internal sealed class ConnectSession : IPeerTransport, IBulkTransport
{
    public const byte ProtocolMajor = 1;
    public const byte ProtocolMinor = 0;

    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(15);

    private readonly Stream _stream;
    private readonly ConnectIdentity _local;
    private readonly PeerStore _peers;
    private readonly bool _isClient;
    private readonly string? _expectedTlsPeerId;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private long _seq;
    private bool _disposed;

    public ConnectSession(
        Stream stream,
        ConnectIdentity local,
        PeerStore peers,
        bool isClient,
        bool pairingAllowed,
        string remoteAddress,
        string? expectedTlsPeerId = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _peers = peers ?? throw new ArgumentNullException(nameof(peers));
        _isClient = isClient;
        PairingAllowed = pairingAllowed;
        RemoteAddress = remoteAddress;
        _expectedTlsPeerId = expectedTlsPeerId;
    }

    public string RemoteId { get; private set; } = string.Empty;

    public string RemoteName { get; private set; } = string.Empty;

    public string RemoteFingerprint { get; private set; } = string.Empty;

    public string RemoteAddress { get; }

    /// <summary>Código de 6 dígitos desta sessão; nulo quando o par já está pinado.</summary>
    public string? PairingSas { get; private set; }

    /// <summary>O outro lado abriu a janela de pareamento (possibilidade, não permissão).</summary>
    public bool PairingAllowed { get; private set; }

    public byte NegotiatedMinor { get; private set; } = ProtocolMinor;

    public bool IsPaired => RemoteId.Length > 0 && _peers.IsPaired(RemoteId);

    private string? RemoteSpkiBase64 { get; set; }

    /// <summary>Executa o handshake no papel em que a sessão foi criada.</summary>
    /// <summary>
    /// Envia um bloco cru. Usa o mesmo cadeado das mensagens, para um bloco nunca se misturar com um
    /// frame JSON que outra thread esteja escrevendo.
    /// </summary>
    public async ValueTask WriteBulkAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (data.Length == 0)
        {
            await WriteBulkEndAsync(token).ConfigureAwait(false);
            return;
        }

        if (data.Length > BulkFrames.MaxBlockBytes)
            throw new ArgumentOutOfRangeException(nameof(data), "bloco acima do limite");

        var header = new byte[BulkFrames.HeaderBytes];
        header[0] = BulkFrames.KindData;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), data.Length);

        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, token).ConfigureAwait(false);
            await _stream.WriteAsync(data, token).ConfigureAwait(false);
            ConnectPerformance.BytesSent(header.Length + data.Length);
            await _stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Fecha a sequência de blocos (cabeçalho de tipo 2, tamanho 0).</summary>
    public async ValueTask WriteBulkEndAsync(CancellationToken token)
    {
        var header = new byte[BulkFrames.HeaderBytes];
        header[0] = BulkFrames.KindEnd;

        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, token).ConfigureAwait(false);
            ConnectPerformance.BytesSent(header.Length);
            await _stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Lê um bloco; <c>null</c> no fim. Depois do fim, o stream volta a ser mensagem normal.</summary>
    public async ValueTask<byte[]?> ReadBulkAsync(CancellationToken token)
    {
        var header = new byte[BulkFrames.HeaderBytes];
        if (!await TryReadExactlyAsync(header, token).ConfigureAwait(false)) return null;

        if (!BulkFrames.TryParseHeader(header, out byte kind, out int length))
            throw new IOException("bloco bulk inválido (tipo " + header[0] + ")");

        if (kind == BulkFrames.KindEnd) return null;

        var buffer = new byte[length];
        if (!await TryReadExactlyAsync(buffer, token).ConfigureAwait(false))
            throw new IOException("bloco bulk truncado");

        return buffer;
    }

    private async Task<bool> TryReadExactlyAsync(byte[] buffer, CancellationToken token)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int chunk = await _stream.ReadAsync(buffer.AsMemory(read), token).ConfigureAwait(false);
            if (chunk <= 0) return false;
            read += chunk;
        }

        return true;
    }
    public Task<(bool Ok, string? Error)> HandshakeAsync(CancellationToken token) =>
        _isClient ? RunClientHandshakeAsync(token) : RunServerHandshakeAsync(token);

    /// <summary>
    /// Confirma (ou recusa) o pareamento depois de o usuário comparar o código. Só pina quando os dois
    /// lados confirmaram <b>o mesmo</b> código; qualquer divergência fecha sem gravar nada.
    /// </summary>
    public async Task<PairingOutcome> PairAsync(bool accept, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsPaired) return new PairingOutcome(true, true, null);

        string? sas = PairingSas;
        if (sas is null) return new PairingOutcome(false, false, "não há código de pareamento nesta sessão");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(PairingTimeout);

        try
        {
            if (!accept)
            {
                await SendAsync(ConnectKinds.PairReject, BuildJson(writer => writer.WriteString("reason", "user")), deadline.Token).ConfigureAwait(false);
                return new PairingOutcome(false, false, "pareamento recusado pelo usuário");
            }

            await SendAsync(ConnectKinds.PairConfirm, BuildJson(writer => writer.WriteString("sas", sas)), deadline.Token).ConfigureAwait(false);

            var (status, frame, error) = await ReceiveAsync(deadline.Token).ConfigureAwait(false);
            if (status != ConnectFrameStatus.Frame || frame is null)
                return new PairingOutcome(false, false, "sem resposta ao pareamento: " + (error ?? status.ToString()));

            if (frame.Kind == ConnectKinds.PairReject)
                return new PairingOutcome(false, false, "o outro dispositivo recusou o pareamento");

            if (frame.Kind != ConnectKinds.PairConfirm)
                return new PairingOutcome(false, false, "resposta inesperada ao pareamento: " + frame.Kind);

            string? remoteSas = ReadSas(frame.PayloadJson);
            if (remoteSas is null || !HandshakeTranscript.FixedTimeEquals(remoteSas, sas))
                return new PairingOutcome(false, false, "os códigos não conferem entre os dispositivos");

            if (RemoteSpkiBase64 is null) return new PairingOutcome(false, false, "SPKI do par ausente na sessão");

            var record = new PeerRecord
            {
                Id = RemoteId,
                DisplayName = RemoteName,
                SpkiBase64 = RemoteSpkiBase64,
                Fingerprint = RemoteFingerprint,
                Capabilities = ConnectCapability.Preview,
                Authorizations = PeerAuthorizations.None,
                PairedAtUtc = DateTimeOffset.UtcNow,
                LastSeenUtc = DateTimeOffset.UtcNow,
                LastAddress = RemoteAddress,
            };

            if (!_peers.Upsert(record, out var saveError))
                return new PairingOutcome(false, false, "não foi possível gravar o par: " + saveError);

            PairingSas = null;
            ConnectLog.Info($"Connect: pareado com '{RemoteName}' ({RemoteId[..12]}…) de {RemoteAddress}.");
            return new PairingOutcome(true, true, null);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return new PairingOutcome(false, false, "pareamento interrompido: " + ex.Message);
        }
    }

    /// <summary>Remove o pin deste par. A confiança acaba aqui, mesmo que o aviso não chegue ao outro lado.</summary>
    public bool Revoke()
    {
        if (RemoteId.Length == 0) return false;

        _peers.Remove(RemoteId, out bool removed);
        ConnectLog.Info("Connect: par revogado (" + (removed ? "existia" : "não estava salvo") + ").");
        return removed;
    }

    /// <summary>Envia uma mensagem de controle. Payload nulo vira <c>null</c> no envelope.</summary>
    public async Task SendAsync(string kind, string? payloadJson, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var bytes = ConnectFrameCodec.Encode(kind, payloadJson, Interlocked.Increment(ref _seq));

        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, token).ConfigureAwait(false);
            ConnectPerformance.BytesSent(bytes.Length);
            await _stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Lê a próxima mensagem. Antes do pareamento só passam os tipos permitidos — qualquer payload
    /// (clipboard, arquivo, input) é recusado aqui, não no handler.
    /// </summary>
    public async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var result = await ConnectFrameCodec.ReadAsync(_stream, ConnectFrameCodec.MaxControlBytes, token).ConfigureAwait(false);
        if (result.Status != ConnectFrameStatus.Frame) return result;

        var frame = result.Frame!;
        if (ConnectKinds.IsAllowedBeforePairing(frame.Kind) || IsPaired) return result;

        ConnectLog.Warn("Connect: mensagem " + frame.Kind + " recusada antes do pareamento.");
        return (ConnectFrameStatus.Invalid, null, "mensagem recusada antes do pareamento: " + frame.Kind);
    }

    private async Task<(bool Ok, string? Error)> RunClientHandshakeAsync(CancellationToken token)
    {
        var clientNonce = HandshakeTranscript.RandomNonce();

        await SendAsync(ConnectKinds.Hello, BuildJson(writer =>
        {
            writer.WriteNumber("protocolMajor", ProtocolMajor);
            writer.WriteNumber("protocolMinor", ProtocolMinor);
            writer.WriteString("instanceId", _instanceId);
            writer.WriteString("name", SanitizeName(Environment.MachineName));
            writer.WriteString("os", "windows");
            writer.WriteString("appVersion", AppInfo.Version);
            writer.WriteString("spki", _local.SpkiBase64);
            writer.WriteString("nonce", Convert.ToBase64String(clientNonce));
        }), token).ConfigureAwait(false);

        var (status, frame, readError) = await ConnectFrameCodec
            .ReadAsync(_stream, ConnectFrameCodec.MaxControlBytes, token).ConfigureAwait(false);
        if (status != ConnectFrameStatus.Frame || frame is null)
            return (false, "sem resposta ao HELLO: " + (readError ?? status.ToString()));

        if (frame.Kind == ConnectKinds.Error) return (false, "o servidor recusou a sessão: " + ReadErrorCode(frame.PayloadJson));
        if (frame.Kind != ConnectKinds.HelloAck) return (false, "resposta inesperada ao HELLO: " + frame.Kind);

        if (!TryParseHelloAck(frame.PayloadJson, out var ack, out var ackError) || ack is null)
            return (false, "HELLO_ACK inválido: " + ackError);

        if (ack.Major != ProtocolMajor) return (false, "versão maior incompatível: " + ack.Major);

        string peerId = ConnectIdentity.ComputeIdFromBase64(ack.SpkiBase64);
        if (peerId.Length != 64) return (false, "SPKI inválido no HELLO_ACK");

        // O certificado do TLS (quando houver) e a identidade assinada precisam ser o mesmo par de chaves.
        if (_expectedTlsPeerId is not null && !string.Equals(_expectedTlsPeerId, peerId, StringComparison.OrdinalIgnoreCase))
            return (false, "certificado do transporte não corresponde à identidade do handshake");

        var clientHash = ConnectIdentity.Hash(_local.Id);
        var serverHash = Convert.FromHexString(peerId);
        byte minor = Math.Min(ProtocolMinor, ack.Minor);

        var transcript = HandshakeTranscript.Build(HandshakeTranscript.StageServer, ProtocolMajor, minor,
            clientHash, serverHash, clientNonce, ack.Nonce);

        if (!ConnectIdentity.TryVerify(Convert.FromBase64String(ack.SpkiBase64), transcript, ack.Signature))
            return (false, "assinatura do servidor inválida (MITM ou chave trocada)");

        RemoteId = peerId;
        RemoteName = ack.Name;
        RemoteFingerprint = FormatFingerprint(peerId);
        RemoteSpkiBase64 = ack.SpkiBase64;
        PairingAllowed = ack.PairingAllowed;
        NegotiatedMinor = minor;

        if (!ack.Paired && !ack.PairingAllowed) return (false, "o servidor exige pareamento e não abriu janela");

        PairingSas = ack.Paired
            ? null
            : HandshakeTranscript.ComputeSas(ProtocolMajor, minor, _local.Id, clientNonce, peerId, ack.Nonce);

        var confirm = HandshakeTranscript.Build(HandshakeTranscript.StageClient, ProtocolMajor, minor,
            clientHash, serverHash, clientNonce, ack.Nonce);
        await SendAsync(ConnectKinds.HelloConfirm, BuildJson(writer =>
        {
            writer.WriteString("signature", Convert.ToBase64String(_local.Sign(confirm)));
        }), token).ConfigureAwait(false);

        ConnectLog.Info($"Connect: sessão com '{RemoteName}' ({peerId[..12]}…) em {RemoteAddress}"
                        + (ack.Paired ? "; par já pinado." : "; pareamento pendente."));
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> RunServerHandshakeAsync(CancellationToken token)
    {
        var serverNonce = HandshakeTranscript.RandomNonce();

        var (status, frame, readError) = await ConnectFrameCodec
            .ReadAsync(_stream, ConnectFrameCodec.MaxControlBytes, token).ConfigureAwait(false);
        if (status != ConnectFrameStatus.Frame || frame is null)
            return (false, "sem HELLO: " + (readError ?? status.ToString()));
        if (frame.Kind != ConnectKinds.Hello) return (false, "esperava HELLO, veio " + frame.Kind);

        if (!TryParseHello(frame.PayloadJson, out var hello, out var helloError) || hello is null)
        {
            await SendErrorAsync("bad-hello", token).ConfigureAwait(false);
            return (false, "HELLO inválido: " + helloError);
        }

        if (hello.Major != ProtocolMajor)
        {
            await SendErrorAsync("protocol", token).ConfigureAwait(false);
            return (false, "versão maior incompatível: " + hello.Major);
        }

        bool paired = _peers.IsPaired(hello.PeerId);
        if (!paired && !PairingAllowed)
        {
            await SendErrorAsync("pairing-required", token).ConfigureAwait(false);
            return (false, "par não pinado e janela de pareamento fechada");
        }

        var clientHash = ConnectIdentity.Hash(hello.PeerId);
        var serverHash = ConnectIdentity.Hash(_local.Id);
        byte minor = Math.Min(ProtocolMinor, hello.Minor);

        var transcript = HandshakeTranscript.Build(HandshakeTranscript.StageServer, ProtocolMajor, minor,
            clientHash, serverHash, hello.Nonce, serverNonce);

        await SendAsync(ConnectKinds.HelloAck, BuildJson(writer =>
        {
            writer.WriteNumber("protocolMajor", ProtocolMajor);
            writer.WriteNumber("protocolMinor", minor);
            writer.WriteString("name", SanitizeName(Environment.MachineName));
            writer.WriteString("spki", _local.SpkiBase64);
            writer.WriteString("nonce", Convert.ToBase64String(serverNonce));
            writer.WriteBoolean("paired", paired);
            writer.WriteBoolean("pairingAllowed", PairingAllowed);
            writer.WriteString("signature", Convert.ToBase64String(_local.Sign(transcript)));
        }), token).ConfigureAwait(false);

        var (confirmStatus, confirmFrame, confirmError) = await ConnectFrameCodec
            .ReadAsync(_stream, ConnectFrameCodec.MaxControlBytes, token).ConfigureAwait(false);
        if (confirmStatus != ConnectFrameStatus.Frame || confirmFrame is null)
            return (false, "sem HELLO_CONFIRM: " + (confirmError ?? confirmStatus.ToString()));
        if (confirmFrame.Kind != ConnectKinds.HelloConfirm) return (false, "esperava HELLO_CONFIRM, veio " + confirmFrame.Kind);

        if (!TryReadSignature(confirmFrame.PayloadJson, out var signature, out var signatureError))
            return (false, "HELLO_CONFIRM inválido: " + signatureError);

        var expected = HandshakeTranscript.Build(HandshakeTranscript.StageClient, ProtocolMajor, minor,
            clientHash, serverHash, hello.Nonce, serverNonce);

        if (!ConnectIdentity.TryVerify(hello.Spki, expected, signature))
        {
            await SendErrorAsync("bad-signature", token).ConfigureAwait(false);
            return (false, "assinatura do cliente inválida (MITM ou chave trocada)");
        }

        RemoteId = hello.PeerId;
        RemoteName = hello.Name;
        RemoteFingerprint = FormatFingerprint(hello.PeerId);
        RemoteSpkiBase64 = Convert.ToBase64String(hello.Spki);
        NegotiatedMinor = minor;

        PairingSas = paired
            ? null
            : HandshakeTranscript.ComputeSas(ProtocolMajor, minor, hello.PeerId, hello.Nonce, _local.Id, serverNonce);

        ConnectLog.Info($"Connect: sessão aceita de '{RemoteName}' ({hello.PeerId[..12]}…) em {RemoteAddress}"
                        + (paired ? "; par pinado." : "; pareamento pendente."));
        return (true, null);
    }

    private async Task SendErrorAsync(string code, CancellationToken token)
    {
        try
        {
            await SendAsync(ConnectKinds.Error, BuildJson(writer => writer.WriteString("code", code)), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // O fechamento já comunica a recusa.
        }
    }

    private sealed record HelloClaim(byte Major, byte Minor, string Name, byte[] Spki, string PeerId, byte[] Nonce);

    private sealed record HelloAckClaim(byte Major, byte Minor, string Name, string SpkiBase64, byte[] Nonce, bool Paired, bool PairingAllowed, byte[] Signature);

    private static bool TryParseHello(string? payloadJson, out HelloClaim? hello, out string? error)
    {
        hello = null;
        error = null;
        if (!TryOpenObject(payloadJson, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadByte(root, "protocolMajor", out byte major, out error)) return false;
            if (!TryReadByte(root, "protocolMinor", out byte minor, out error)) return false;
            if (!TryReadText(root, "instanceId", 64, out _, out error)) return false;
            if (!TryReadText(root, "name", 64, out var name, out error)) return false;
            if (!TryReadText(root, "spki", 512, out var spkiText, out error)) return false;
            if (!TryReadBytes(root, "nonce", 32, out var nonce, out error)) return false;

            byte[] spki;
            try
            {
                spki = Convert.FromBase64String(spkiText!);
            }
            catch (FormatException)
            {
                error = "spki não é base64";
                return false;
            }

            hello = new HelloClaim(major, minor, SanitizeName(name), spki, ConnectIdentity.ComputeId(spki), nonce!);
            return true;
        }
    }

    private static bool TryParseHelloAck(string? payloadJson, out HelloAckClaim? ack, out string? error)
    {
        ack = null;
        error = null;
        if (!TryOpenObject(payloadJson, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadByte(root, "protocolMajor", out byte major, out error)) return false;
            if (!TryReadByte(root, "protocolMinor", out byte minor, out error)) return false;
            if (!TryReadText(root, "name", 64, out var name, out error)) return false;
            if (!TryReadText(root, "spki", 512, out var spki, out error)) return false;
            if (!TryReadBytes(root, "nonce", 32, out var nonce, out error)) return false;
            if (!TryReadBytes(root, "signature", 128, out var signature, out error)) return false;
            if (!root.TryGetProperty("paired", out var paired) || paired.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "paired ausente";
                return false;
            }

            if (!root.TryGetProperty("pairingAllowed", out var allowed) || allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "pairingAllowed ausente";
                return false;
            }

            ack = new HelloAckClaim(major, minor, SanitizeName(name), spki!, nonce!, paired.GetBoolean(), allowed.GetBoolean(), signature!);
            return true;
        }
    }

    private static bool TryReadSignature(string? payloadJson, out byte[] signature, out string? error)
    {
        signature = [];
        error = null;
        if (!TryOpenObject(payloadJson, out var document, out error)) return false;

        using (document)
        {
            if (!TryReadBytes(document!.RootElement, "signature", 128, out var value, out error)) return false;
            signature = value!;
            return true;
        }
    }

    private static string? ReadSas(string? payloadJson)
    {
        if (!TryOpenObject(payloadJson, out var document, out _)) return null;

        using (document)
        {
            if (!document!.RootElement.TryGetProperty("sas", out var sas) || sas.ValueKind != JsonValueKind.String) return null;
            var text = sas.GetString();
            return text is { Length: 6 } ? text : null;
        }
    }

    public static string ReadErrorCode(string? payloadJson)
    {
        if (!TryOpenObject(payloadJson, out var document, out _)) return "desconhecido";

        using (document)
        {
            return document!.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() ?? "desconhecido"
                : "desconhecido";
        }
    }

    private static bool TryOpenObject(string? payloadJson, out JsonDocument? document, out string? error)
    {
        document = null;
        error = null;

        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            error = "payload ausente";
            return false;
        }

        try
        {
            document = JsonDocument.Parse(payloadJson, new JsonDocumentOptions { MaxDepth = ConnectFrameCodec.MaxJsonDepth });
        }
        catch (JsonException ex)
        {
            error = "JSON inválido: " + ex.Message;
            return false;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null;
            error = "payload não é objeto";
            return false;
        }

        return true;
    }

    private static bool TryReadByte(JsonElement root, string name, out byte value, out string? error)
    {
        value = 0;
        error = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number || !element.TryGetByte(out value))
        {
            error = name + " inválido";
            return false;
        }

        return true;
    }

    private static bool TryReadText(JsonElement root, string name, int maxLength, out string? value, out string? error)
    {
        value = null;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = name + " ausente";
            return false;
        }

        var text = element.GetString();
        if (text is null || text.Length > maxLength || text.Any(char.IsControl))
        {
            error = name + " inválido";
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryReadBytes(JsonElement root, string name, int maxBytes, out byte[]? value, out string? error)
    {
        value = null;
        error = null;

        if (!TryReadText(root, name, maxBytes * 2, out var text, out error)) return false;

        try
        {
            var bytes = Convert.FromBase64String(text!);
            if (bytes.Length is 0 || bytes.Length > maxBytes)
            {
                error = name + " com tamanho inválido";
                return false;
            }

            value = bytes;
            return true;
        }
        catch (FormatException)
        {
            error = name + " não é base64";
            return false;
        }
    }

    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "dispositivo";

        var builder = new StringBuilder(Math.Min(name.Length, 64));
        foreach (char character in name.Trim())
        {
            if (builder.Length >= 64) break;
            if (char.IsControl(character)) continue;
            builder.Append(character);
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? "dispositivo" : result;
    }

    public static string FormatFingerprint(string idHex)
    {
        string upper = idHex.ToUpperInvariant();
        var parts = new string[upper.Length / 4];
        for (int index = 0; index < parts.Length; index++) parts[index] = upper.Substring(index * 4, 4);
        return string.Join(' ', parts);
    }

    public static string BuildJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeGate.Dispose();
    }
}
