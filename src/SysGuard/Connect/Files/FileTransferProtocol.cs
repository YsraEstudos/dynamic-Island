using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Manifesto de uma oferta de arquivo.</summary>
internal sealed record TransferOffer(string TransferId, string FileName, long Size, string Sha256);

/// <summary>Cabeçalho de um bloco (os bytes seguem pelo canal de arquivos, nunca no JSON).</summary>
internal sealed record ChunkHeader(string TransferId, int Index, long Offset, int Length);

/// <summary>Bloco com os bytes (base64) — usado no transporte de controle enquanto não há canal dedicado.</summary>
internal sealed record ChunkMessage(string TransferId, int Index, long Offset, byte[] Data);

internal sealed record FileEndMessage(string TransferId, long TotalBytes, string Sha256);

/// <summary>
/// Payloads da transferência (§5.3): manifesto, aceite/recusa, blocos, fim, confirmação e cancelamento.
/// Teto de 1 MiB por bloco e 8 GiB por arquivo; hash sempre em hex de 64 caracteres. Mensagens de
/// arquivo nunca passam antes do pareamento (o gate da sessão cuida disso).
/// </summary>
internal static class FileTransferProtocol
{
    public const int MaxChunkBytes = 1024 * 1024;
    public const long MaxFileBytes = IncomingTransfer.DefaultMaxBytes;
    public const int MaxTransferIdLength = 64;
    public const int MaxReasonLength = 120;

    public static string BuildOffer(TransferOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!IsValidId(offer.TransferId)) throw new ArgumentException("id de transferência inválido", nameof(offer));
        if (offer.Size is < 0 or > MaxFileBytes) throw new ArgumentOutOfRangeException(nameof(offer), "tamanho fora do limite");
        if (!IsHex(offer.Sha256, 64)) throw new ArgumentException("hash inválido", nameof(offer));
        if (string.IsNullOrWhiteSpace(offer.FileName) || offer.FileName.Length > RemoteFileName.MaxInputLength)
            throw new ArgumentException("nome inválido", nameof(offer));

        return BuildJson(writer =>
        {
            writer.WriteString("transferId", offer.TransferId);
            writer.WriteString("fileName", offer.FileName);
            writer.WriteNumber("size", offer.Size);
            writer.WriteString("sha256", offer.Sha256.ToLowerInvariant());
        });
    }

    public static bool TryParseOffer(string? payload, out TransferOffer? offer, out string? error)
    {
        offer = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, "transferId", out string? id, out error)) return false;
            if (!TryReadText(root, "fileName", RemoteFileName.MaxInputLength, out string? fileName, out error)) return false;
            if (!TryReadLong(root, "size", 0, MaxFileBytes, out long size, out error)) return false;
            if (!TryReadText(root, "sha256", 64, out string? sha, out error)) return false;

            if (!IsHex(sha!, 64))
            {
                error = "sha256 inválido";
                return false;
            }

            offer = new TransferOffer(id!, fileName!, size, sha!.ToLowerInvariant());
            return true;
        }
    }

    /// <summary>
    /// Aceite, com o offset em que o receptor quer começar (0 = do início; > 0 = retomada de um
    /// parcial verificado).
    /// </summary>
    public static string BuildAccept(string transferId, long offset = 0, bool bulk = false)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        if (offset < 0 || offset > MaxFileBytes) throw new ArgumentOutOfRangeException(nameof(offset));

        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            if (offset > 0) writer.WriteNumber("offset", offset);
            if (bulk) writer.WriteBoolean("bulk", true);
        });
    }

    /// <summary>Lê o aceite e o offset de retomada (0 quando ausente).</summary>
    public static bool TryParseAccept(string? payload, out string? transferId, out long offset, out string? error) =>
        TryParseAccept(payload, out transferId, out offset, out _, out error);

    public static bool TryParseAccept(string? payload, out string? transferId, out long offset, out bool bulk, out string? error)
    {
        transferId = null;
        offset = 0;
        bulk = false;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, "transferId", out string? id, out error)) return false;

            if (root.TryGetProperty("offset", out var element))
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out offset)
                    || offset < 0 || offset > MaxFileBytes)
                {
                    error = "offset inválido";
                    return false;
                }
            }

            if (root.TryGetProperty("bulk", out var bulkElement))
            {
                if (bulkElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "bulk inválido";
                    return false;
                }

                bulk = bulkElement.GetBoolean();
            }

            transferId = id;
            return true;
        }
    }

    public static string BuildReject(string transferId, string reason)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            writer.WriteString("reason", Truncate(reason, MaxReasonLength));
        });
    }

    public static bool TryParseDecision(string? payload, out string? transferId, out string? reason, out string? error)
    {
        transferId = null;
        reason = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, "transferId", out string? id, out error)) return false;
            reason = ReadText(root, "reason", MaxReasonLength);

            transferId = id;
            return true;
        }
    }

    /// <summary>Bloco completo. O base64 só existe enquanto o canal dedicado de arquivos não entra (ver §5.3).</summary>
    public static string BuildChunk(string transferId, int index, long offset, byte[] data)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        if (offset < 0 || offset > MaxFileBytes) throw new ArgumentOutOfRangeException(nameof(offset));
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is < 1 or > MaxChunkBytes) throw new ArgumentOutOfRangeException(nameof(data));

        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            writer.WriteNumber("index", index);
            writer.WriteNumber("offset", offset);
            writer.WriteNumber("length", data.Length);
            writer.WriteString("data", Convert.ToBase64String(data));
        });
    }

    public static bool TryParseChunk(string? payload, out ChunkMessage? message, out string? error)
    {
        message = null;
        if (!TryParseChunkHeader(payload, out var header, out error) || header is null) return false;

        using var document = JsonDocument.Parse(payload!, new JsonDocumentOptions { MaxDepth = ConnectFrameCodec.MaxJsonDepth });
        if (!document.RootElement.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String)
        {
            error = "data ausente";
            return false;
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(dataElement.GetString() ?? string.Empty);
        }
        catch (FormatException)
        {
            error = "data não é base64";
            return false;
        }

        if (data.Length != header.Length)
        {
            error = "tamanho do bloco não confere";
            return false;
        }

        message = new ChunkMessage(header.TransferId, header.Index, header.Offset, data);
        return true;
    }

    public static string BuildChunkHeader(string transferId, int index, long offset, int length)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        if (offset < 0 || offset > MaxFileBytes) throw new ArgumentOutOfRangeException(nameof(offset));
        if (length is < 1 or > MaxChunkBytes) throw new ArgumentOutOfRangeException(nameof(length));

        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            writer.WriteNumber("index", index);
            writer.WriteNumber("offset", offset);
            writer.WriteNumber("length", length);
        });
    }

    public static bool TryParseChunkHeader(string? payload, out ChunkHeader? header, out string? error)
    {
        header = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, "transferId", out string? id, out error)) return false;
            if (!TryReadInt(root, "index", 0, 1_000_000, out int index, out error)) return false;
            if (!TryReadLong(root, "offset", 0, MaxFileBytes, out long offset, out error)) return false;
            if (!TryReadInt(root, "length", 1, MaxChunkBytes, out int length, out error)) return false;

            header = new ChunkHeader(id!, index, offset, length);
            return true;
        }
    }

    public static string BuildFileEnd(string transferId, long totalBytes, string sha256)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        if (totalBytes is < 0 or > MaxFileBytes) throw new ArgumentOutOfRangeException(nameof(totalBytes));
        if (!IsHex(sha256, 64)) throw new ArgumentException("hash inválido", nameof(sha256));

        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            writer.WriteNumber("totalBytes", totalBytes);
            writer.WriteString("sha256", sha256.ToLowerInvariant());
        });
    }

    public static bool TryParseFileEnd(string? payload, out FileEndMessage? message, out string? error)
    {
        message = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, "transferId", out string? id, out error)) return false;
            if (!TryReadLong(root, "totalBytes", 0, MaxFileBytes, out long total, out error)) return false;
            if (!TryReadText(root, "sha256", 64, out string? sha, out error)) return false;

            if (!IsHex(sha!, 64))
            {
                error = "sha256 inválido";
                return false;
            }

            message = new FileEndMessage(id!, total, sha!.ToLowerInvariant());
            return true;
        }
    }

    public static string BuildCommit(string transferId)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        return BuildJson(writer => writer.WriteString("transferId", transferId));
    }

    public static string BuildCancel(string transferId, string reason)
    {
        if (!IsValidId(transferId)) throw new ArgumentException("id inválido", nameof(transferId));
        return BuildJson(writer =>
        {
            writer.WriteString("transferId", transferId);
            writer.WriteString("reason", Truncate(reason, MaxReasonLength));
        });
    }

    public static bool TryReadTransferId(string? payload, out string? transferId, out string? error)
    {
        transferId = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            return TryReadId(root, "transferId", out transferId, out error);
        }
    }

    private static bool TryReadId(JsonElement root, string name, out string? value, out string? error)
    {
        value = null;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = name + " ausente";
            return false;
        }

        var text = element.GetString();
        if (!IsValidId(text))
        {
            error = name + " inválido";
            return false;
        }

        value = text;
        return true;
    }

    private static bool IsValidId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxTransferIdLength && value.All(char.IsAsciiLetterOrDigit);

    private static bool IsHex(string? value, int length) =>
        value is { Length: > 0 } && value.Length == length && value.All(char.IsAsciiHexDigit);

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string? ReadText(JsonElement root, string name, int max) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            && element.GetString() is { } text && text.Length <= max
                ? text
                : null;

    private static string BuildJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool TryOpen(string? payload, out JsonDocument? document, out string? error)
    {
        document = null;
        error = null;

        if (string.IsNullOrWhiteSpace(payload))
        {
            error = "payload ausente";
            return false;
        }

        try
        {
            document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = ConnectFrameCodec.MaxJsonDepth });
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

    private static bool TryReadText(JsonElement root, string name, int max, out string? value, out string? error)
    {
        value = null;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = name + " ausente";
            return false;
        }

        var text = element.GetString();
        if (text is null || text.Length > max || text.Any(char.IsControl))
        {
            error = name + " inválido";
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryReadInt(JsonElement root, string name, int min, int max, out int value, out string? error)
    {
        value = 0;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out value) || value < min || value > max)
        {
            error = name + " inválido";
            return false;
        }

        return true;
    }

    private static bool TryReadLong(JsonElement root, string name, long min, long max, out long value, out string? error)
    {
        value = 0;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt64(out value) || value < min || value > max)
        {
            error = name + " inválido";
            return false;
        }

        return true;
    }
}
