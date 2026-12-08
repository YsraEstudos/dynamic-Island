using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Como a leitura de um frame terminou.</summary>
internal enum ConnectFrameStatus
{
    Frame,

    /// <summary>O outro lado fechou a conexão sem enviar nada.</summary>
    EndOfStream,

    /// <summary>Comprimento acima do teto do canal: não alocar, fechar.</summary>
    TooLarge,

    /// <summary>JSON inválido, envelope fora do formato ou tipo de mensagem desconhecido.</summary>
    Invalid,
}

/// <summary>
/// Um frame do protocolo v1: envelope JSON com prefixo de comprimento big-endian de 32 bits.
/// <c>{"v":1,"kind":"HELLO","requestId":null,"sessionId":null,"seq":0,"payload":{...}}</c>.
/// O payload é JSON cru (string) porque cada mensagem valida os próprios campos; nada é desserializado
/// por reflexão e nada é alocado proporcionalmente ao conteúdo antes do teto ser checado.
/// </summary>
internal sealed record ConnectFrame(string Kind, string? RequestId, string? SessionId, long Seq, string? PayloadJson)
{
    public const int ProtocolVersion = 1;

    public override string ToString() => Kind + " seq=" + Seq;
}

/// <summary>
/// Codec dos frames. Teto por tipo de canal (controle 64 KiB, input 16 KiB, como no §5.3 do plano),
/// verificação do comprimento antes de alocar, profundidade máxima de JSON, campos obrigatórios,
/// tipos desconhecidos recusados e nenhum campo extra no envelope da v1.
/// </summary>
internal static class ConnectFrameCodec
{
    public const int MaxControlBytes = 64 * 1024;
    public const int MaxInputBytes = 16 * 1024;
    public const int MaxKindBytes = 32;
    public const int MaxIdBytes = 64;
    public const int MaxJsonDepth = 16;

    /// <summary>Tipos aceitos na v1. Qualquer outro é recusado (não é "campo desconhecido").</summary>
    public static IReadOnlySet<string> KnownKinds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ConnectKinds.Hello,
        ConnectKinds.HelloAck,
        ConnectKinds.HelloConfirm,
        ConnectKinds.Ping,
        ConnectKinds.Pong,
        ConnectKinds.Enter,
        ConnectKinds.EnterAck,
        ConnectKinds.Leave,
        ConnectKinds.MoveBatch,
        ConnectKinds.Button,
        ConnectKinds.Key,
        ConnectKinds.Wheel,
        ConnectKinds.ReleaseAll,
        ConnectKinds.InputHeartbeat,
        ConnectKinds.ClipOffer,
        ConnectKinds.ClipInline,
        ConnectKinds.ClipGet,
        ConnectKinds.ClipData,
        ConnectKinds.ClipAck,
        ConnectKinds.ClipClear,
        ConnectKinds.TransferOffer,
        ConnectKinds.TransferAccept,
        ConnectKinds.TransferReject,
        ConnectKinds.Chunk,
        ConnectKinds.FileEnd,
        ConnectKinds.FileCommit,
        ConnectKinds.FileCancel,
        ConnectKinds.PairConfirm,
        ConnectKinds.PairReject,
        ConnectKinds.Revoke,
        ConnectKinds.Error,
    };

    private static readonly byte[] EmptyPayload = "null"u8.ToArray();

    public static byte[] Encode(string kind, string? payloadJson = null, long seq = 0, string? requestId = null, string? sessionId = null)
    {
        ValidateKindForEncode(kind);
        if (payloadJson is { Length: > MaxControlBytes })
            throw new ArgumentException("payload grande demais para um frame de controle", nameof(payloadJson));

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", ConnectFrame.ProtocolVersion);
            writer.WriteString("kind", kind);
            if (requestId is null) writer.WriteNull("requestId"); else writer.WriteString("requestId", requestId);
            if (sessionId is null) writer.WriteNull("sessionId"); else writer.WriteString("sessionId", sessionId);
            writer.WriteNumber("seq", seq);
            writer.WritePropertyName("payload");
            if (payloadJson is null)
                writer.WriteNullValue();
            else
                writer.WriteRawValue(payloadJson, skipInputValidation: false);
            writer.WriteEndObject();
        }

        var body = buffer.WrittenSpan;
        var framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed, body.Length);
        body.CopyTo(framed.AsSpan(4));
        return framed;
    }

    /// <summary>Lê um frame com teto. Não aloca o corpo antes de comparar o comprimento com o teto.</summary>
    public static async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReadAsync(
        Stream stream,
        int maxBytes,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes < 256) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        var header = new byte[4];
        int read = await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
        if (read == 0) return (ConnectFrameStatus.EndOfStream, null, null);
        if (read < 4) return (ConnectFrameStatus.Invalid, null, "cabeçalho de comprimento truncado");

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0) return (ConnectFrameStatus.Invalid, null, "comprimento inválido");
        if (length > maxBytes) return (ConnectFrameStatus.TooLarge, null, "frame de " + length + " bytes acima do teto " + maxBytes);

        var body = new byte[length];
        if (await ReadExactlyAsync(stream, body, token).ConfigureAwait(false) != length)
            return (ConnectFrameStatus.Invalid, null, "corpo truncado");

        return Parse(body);
    }

    /// <summary>Valida um envelope já lido (separado da rede para o teste cobrir cada regra).</summary>
    public static (ConnectFrameStatus Status, ConnectFrame? Frame, string? Error) Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length is 0 or > MaxControlBytes) return (ConnectFrameStatus.TooLarge, null, "corpo fora do teto");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions
            {
                MaxDepth = MaxJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            return (ConnectFrameStatus.Invalid, null, "JSON inválido: " + ex.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (ConnectFrameStatus.Invalid, null, "envelope não é objeto");

            // Campos exatos da v1: duplicado ou extra é recusado (v1 é estrito de propósito).
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!IsKnownField(property.Name)) return (ConnectFrameStatus.Invalid, null, "campo desconhecido no envelope: " + property.Name);
                if (!seen.Add(property.Name)) return (ConnectFrameStatus.Invalid, null, "campo repetido no envelope: " + property.Name);
            }

            if (!root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int versionValue))
                return (ConnectFrameStatus.Invalid, null, "sem versão do protocolo");

            if (versionValue != ConnectFrame.ProtocolVersion)
                return (ConnectFrameStatus.Invalid, null, "versão de protocolo não suportada: " + versionValue);

            if (!root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
                return (ConnectFrameStatus.Invalid, null, "sem tipo de mensagem");

            string kindText = kind.GetString() ?? string.Empty;
            if (kindText.Length is 0 or > MaxKindBytes) return (ConnectFrameStatus.Invalid, null, "tipo com tamanho inválido");
            if (!KnownKinds.Contains(kindText)) return (ConnectFrameStatus.Invalid, null, "tipo desconhecido: " + kindText);

            string? requestId;
            if (!TryReadOptionalId(root, "requestId", out requestId, out var requestError))
                return (ConnectFrameStatus.Invalid, null, requestError);

            string? sessionId;
            if (!TryReadOptionalId(root, "sessionId", out sessionId, out var sessionError))
                return (ConnectFrameStatus.Invalid, null, sessionError);

            if (!root.TryGetProperty("seq", out var seq) || seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out long seqValue) || seqValue < 0)
                return (ConnectFrameStatus.Invalid, null, "seq inválido");

            if (!root.TryGetProperty("payload", out var payload))
                return (ConnectFrameStatus.Invalid, null, "sem payload");

            string? payloadJson = payload.ValueKind == JsonValueKind.Null ? null : payload.GetRawText();
            if (payloadJson is { Length: > MaxControlBytes }) return (ConnectFrameStatus.Invalid, null, "payload grande demais");

            return (ConnectFrameStatus.Frame, new ConnectFrame(kindText, requestId, sessionId, seqValue, payloadJson), null);
        }
    }

    private static bool TryReadOptionalId(JsonElement root, string name, out string? value, out string? error)
    {
        value = null;
        error = null;

        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.String)
        {
            error = name + " não é texto";
            return false;
        }

        var text = element.GetString();
        if (string.IsNullOrEmpty(text)) return true;
        if (text.Length > MaxIdBytes)
        {
            error = name + " grande demais";
            return false;
        }

        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (char.IsControl(character))
            {
                error = name + " com carácter de controle";
                return false;
            }
        }

        value = text;
        return true;
    }

    private static bool IsKnownField(string name) =>
        name is "v" or "kind" or "requestId" or "sessionId" or "seq" or "payload";

    private static void ValidateKindForEncode(string kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > MaxKindBytes)
            throw new ArgumentException("tipo de mensagem inválido", nameof(kind));
        if (!KnownKinds.Contains(kind))
            throw new ArgumentException("tipo de mensagem desconhecido: " + kind, nameof(kind));
    }

    private static async Task<int> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        return total;
    }
}

/// <summary>Nomes dos tipos de mensagem da v1, em um lugar só.</summary>
internal static class ConnectKinds
{
    public const string Hello = "HELLO";
    public const string HelloAck = "HELLO_ACK";
    public const string HelloConfirm = "HELLO_CONFIRM";
    public const string Ping = "PING";
    public const string Pong = "PONG";
    public const string Enter = "ENTER";
    public const string EnterAck = "ENTER_ACK";
    public const string Leave = "LEAVE";
    public const string MoveBatch = "MOVE_BATCH";
    public const string Button = "BUTTON";
    public const string Key = "KEY";
    public const string Wheel = "WHEEL";
    public const string ReleaseAll = "RELEASE_ALL";
    public const string InputHeartbeat = "INPUT_HEARTBEAT";
    public const string ClipOffer = "CLIP_OFFER";
    public const string ClipInline = "CLIP_INLINE";
    public const string ClipGet = "CLIP_GET";
    public const string ClipData = "CLIP_DATA";
    public const string ClipAck = "CLIP_ACK";
    public const string ClipClear = "CLIP_CLEAR";
    public const string TransferOffer = "TRANSFER_OFFER";
    public const string TransferAccept = "TRANSFER_ACCEPT";
    public const string TransferReject = "TRANSFER_REJECT";
    public const string Chunk = "CHUNK";
    public const string FileEnd = "FILE_END";
    public const string FileCommit = "COMMIT";
    public const string FileCancel = "CANCEL";
    public const string PairConfirm = "PAIR_CONFIRM";
    public const string PairReject = "PAIR_REJECT";
    public const string Revoke = "REVOKE";
    public const string Error = "ERROR";

    /// <summary>True quando a mensagem pode ser trocada antes do pareamento (nada de conteúdo).</summary>
    public static bool IsAllowedBeforePairing(string kind) => kind is PairConfirm or PairReject or Error or Ping or Pong;

    /// <summary>Mensagens da captura de input. Nunca passam antes do pareamento.</summary>
    public static bool IsInputKind(string kind) => kind is Enter or EnterAck or Leave or MoveBatch or Button or Key or Wheel
        or ReleaseAll or InputHeartbeat;

    /// <summary>Mensagens do clipboard. Nunca passam antes do pareamento.</summary>
    public static bool IsClipboardKind(string kind) => kind is ClipOffer or ClipInline or ClipGet or ClipData or ClipAck or ClipClear;

    /// <summary>Mensagens de transferência de arquivos. Nunca passam antes do pareamento.</summary>
    public static bool IsFileKind(string kind) => kind is TransferOffer or TransferAccept or TransferReject or Chunk
        or FileEnd or FileCommit or FileCancel;
}
