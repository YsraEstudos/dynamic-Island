using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Oferta de um item de clipboard (sem o conteúdo quando ele é grande).</summary>
internal sealed record ClipboardOffer(string Id, string Format, int Bytes, string Sha256, string? Preview);

internal sealed record ClipboardRichText(string Format, string Text);

/// <summary>Texto simples com formatação opcional para receptores que a reconhecem.</summary>
internal sealed record ClipboardText(string Id, string Text, string Sha256, ClipboardRichText? Rich = null);

/// <summary>
/// Payloads do clipboard (§5.3, §7). Nesta primeira versão só texto: oferta, envio inline, pedido sob
/// demanda, resposta, confirmação e limpeza. Nada de histórico por padrão e nada de imagem/RTF ainda.
/// </summary>
internal static class ClipboardProtocol
{
    /// <summary>Mesmo teto da captura da ilha — acima disso o texto chegaria truncado do outro lado.</summary>
    public const int MaxInlineChars = 20_000;

    /// <summary>Limite do item anunciado mas não embutido (fica para o canal próprio na fase 6).</summary>
    public const int MaxAdvertisedBytes = 2 * 1024 * 1024;

    /// <summary>Teto da imagem embutida no controle (PNG). Acima disso vira oferta + blocos crus.</summary>
    public const int MaxInlineImageBytes = 47 * 1024;

    /// <summary>Teto de uma imagem oferecida por `CLIP_OFFER` (vai crua nos blocos, não em base64).</summary>
    public const int MaxOfferedImageBytes = 32 * 1024 * 1024;

    public const int MaxPreviewChars = 80;

    /// <summary>Teto de conteúdo rico (HTML/RTF) por item.</summary>
    public const int MaxInlineRichChars = 512 * 1024;
    public const int MaxIdLength = 64;

    public static string BuildOffer(ClipboardOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!IsValidId(offer.Id)) throw new ArgumentException("id inválido", nameof(offer));
        if (!IsKnownFormat(offer.Format)) throw new ArgumentException("formato inválido", nameof(offer));
        if (offer.Bytes < 0 || offer.Bytes > MaxOfferedImageBytes) throw new ArgumentOutOfRangeException(nameof(offer));
        if (!IsHex64(offer.Sha256)) throw new ArgumentException("hash inválido", nameof(offer));

        return BuildJson(writer =>
        {
            writer.WriteString("id", offer.Id);
            writer.WriteString("format", offer.Format);
            writer.WriteNumber("bytes", offer.Bytes);
            writer.WriteString("sha256", offer.Sha256.ToLowerInvariant());
            if (offer.Preview is { Length: > 0 })
                writer.WriteString("preview", offer.Preview.Length > MaxPreviewChars ? offer.Preview[..MaxPreviewChars] : offer.Preview);
        });
    }

    public static bool TryParseOffer(string? payload, out ClipboardOffer? offer, out string? error)
    {
        offer = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, out string? id, out error)) return false;
            if (!TryReadFormat(root, out string? format, out error)) return false;
            if (!TryReadInt(root, "bytes", 0, MaxOfferedImageBytes, out int bytes, out error)) return false;
            if (!TryReadText(root, "sha256", 64, out string? sha, out error) || !IsHex64(sha!))
            {
                error = "sha256 inválido";
                return false;
            }

            offer = new ClipboardOffer(id!, format!, bytes, sha!.ToLowerInvariant(), ReadText(root, "preview", MaxPreviewChars));
            return true;
        }
    }

    public static string BuildInline(ClipboardText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsValidId(text.Id)) throw new ArgumentException("id inválido", nameof(text));
        if (text.Text.Length > MaxInlineChars) throw new ArgumentOutOfRangeException(nameof(text), "texto acima do limite");
        if (!IsHex64(text.Sha256)) throw new ArgumentException("hash inválido", nameof(text));

        return BuildJson(writer =>
        {
            writer.WriteString("id", text.Id);
            writer.WriteString("format", "text");
            writer.WriteString("sha256", text.Sha256.ToLowerInvariant());
            writer.WriteString("text", text.Text);
            if (text.Rich is { Format: "html" or "rtf", Text.Length: > 0 and <= MaxInlineRichChars } rich)
            {
                writer.WriteString("richFormat", rich.Format);
                writer.WriteString("richText", rich.Text);
            }
        });
    }

    public static bool TryParseInline(string? payload, out ClipboardText? text, out string? error)
    {
        text = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, out string? id, out error)) return false;
            if (!TryReadFormat(root, out string? format, out error)) return false;
            if (!string.Equals(format, "text", StringComparison.Ordinal))
            {
                error = "formato não embutido: " + format;
                return false;
            }

            if (!TryReadText(root, "sha256", 64, out string? sha, out error) || !IsHex64(sha!))
            {
                error = "sha256 inválido";
                return false;
            }

            if (!root.TryGetProperty("text", out var element) || element.ValueKind != JsonValueKind.String)
            {
                error = "texto ausente";
                return false;
            }

            string value = element.GetString() ?? string.Empty;
            if (value.Length > MaxInlineChars)
            {
                error = "texto acima do limite";
                return false;
            }

            string? richFormat = ReadText(root, "richFormat", 4);
            string? richContent = ReadText(root, "richText", MaxInlineRichChars);
            var rich = richFormat is "html" or "rtf" && !string.IsNullOrEmpty(richContent)
                ? new ClipboardRichText(richFormat, richContent)
                : null;
            text = new ClipboardText(id!, value, sha!.ToLowerInvariant(), rich);
            return true;
        }
    }

    /// <summary>Item de imagem embutido: PNG em base64 (o receptor decodifica e põe no clipboard).</summary>
    public static string BuildInlineImage(string id, byte[] png, out string? sha256)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (!IsValidId(id)) throw new ArgumentException("id inválido", nameof(id));
        if (png.Length == 0 || png.Length > MaxInlineImageBytes) throw new ArgumentOutOfRangeException(nameof(png), "imagem acima do limite");

        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();
        sha256 = hash;
        string data = Convert.ToBase64String(png);

        return BuildJson(writer =>
        {
            writer.WriteString("id", id);
            writer.WriteString("format", "png");
            writer.WriteString("sha256", hash);
            writer.WriteString("data", data);
        });
    }

    public static bool TryParseInlineImage(string? payload, out string? id, out byte[]? png, out string? sha256, out string? error)
    {
        id = null;
        png = null;
        sha256 = null;

        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, out id, out error)) return false;
            if (!TryReadFormat(root, out string? format, out error)) return false;
            if (!string.Equals(format, "png", StringComparison.Ordinal))
            {
                error = "formato não é imagem: " + format;
                return false;
            }

            if (!TryReadText(root, "sha256", 64, out sha256, out error) || !IsHex64(sha256!))
            {
                error = "sha256 inválido";
                return false;
            }

            if (!root.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String)
            {
                error = "data ausente";
                return false;
            }

            try
            {
                png = Convert.FromBase64String(dataElement.GetString() ?? string.Empty);
            }
            catch (FormatException)
            {
                error = "base64 inválido";
                return false;
            }

            if (png.Length == 0 || png.Length > MaxInlineImageBytes)
            {
                error = "imagem fora do limite";
                return false;
            }

            return true;
        }
    }

    /// <summary>Texto rico embutido (HTML ou RTF). O conteúdo vai em <c>text</c>, sem escapes extras.</summary>
    public static string BuildRich(string id, string format, string content)
    {
        if (!IsValidId(id)) throw new ArgumentException("id inválido", nameof(id));
        if (format is not ("html" or "rtf")) throw new ArgumentException("formato rico inválido", nameof(format));
        if (content.Length == 0 || content.Length > MaxInlineRichChars) throw new ArgumentOutOfRangeException(nameof(content));

        string hash = HashText(content);

        return BuildJson(writer =>
        {
            writer.WriteString("id", id);
            writer.WriteString("format", format);
            writer.WriteString("sha256", hash);
            writer.WriteString("text", content);
        });
    }

    public static bool TryParseInlineRich(
        string? payload,
        out string? id,
        out string? format,
        out string? content,
        out string? sha256,
        out string? error)
    {
        id = null;
        format = null;
        content = null;
        sha256 = null;

        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, out id, out error)) return false;
            if (!TryReadFormat(root, out format, out error)) return false;
            if (format is not ("html" or "rtf"))
            {
                error = "formato não é rico: " + format;
                return false;
            }

            if (!TryReadText(root, "sha256", 64, out sha256, out error) || !IsHex64(sha256!))
            {
                error = "sha256 inválido";
                return false;
            }

            if (!root.TryGetProperty("text", out var element) || element.ValueKind != JsonValueKind.String)
            {
                error = "conteúdo ausente";
                return false;
            }

            string value = element.GetString() ?? string.Empty;
            if (value.Length == 0 || value.Length > MaxInlineRichChars)
            {
                error = "conteúdo rico fora do limite";
                return false;
            }

            content = value;
            return true;
        }
    }

    public static string BuildRequest(string id) => BuildIdOnly(id, "id");

    public static bool TryParseId(string? payload, out string? id, out string? error)
    {
        id = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            return TryReadId(document!.RootElement, out id, out error);
        }
    }

    public static string BuildAck(string id, bool accepted) =>
        BuildJson(writer =>
        {
            writer.WriteString("id", id);
            writer.WriteBoolean("accepted", accepted);
        });

    public static bool TryParseAck(string? payload, out string? id, out bool accepted, out string? error)
    {
        id = null;
        accepted = false;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadId(root, out id, out error)) return false;
            if (!root.TryGetProperty("accepted", out var element) || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "accepted inválido";
                return false;
            }

            accepted = element.GetBoolean();
            return true;
        }
    }

    public static string BuildClear(string? id, string reason) =>
        BuildJson(writer =>
        {
            if (id is not null) writer.WriteString("id", id);
            writer.WriteString("reason", reason.Length > 120 ? reason[..120] : reason);
        });

    /// <summary>SHA-256 de um texto em hex minúsculo (o id de conteúdo usado no dedupe).</summary>
    public static string HashText(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static bool IsKnownFormat(string? format) => format is "text" or "png" or "bmp" or "html" or "rtf";

    private static string BuildIdOnly(string id, string property)
    {
        if (!IsValidId(id)) throw new ArgumentException("id inválido", nameof(id));
        return BuildJson(writer => writer.WriteString(property, id));
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsHex64(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static string BuildJson(Action<Utf8JsonWriter> write)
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

    private static bool TryReadId(JsonElement root, out string? id, out string? error)
    {
        id = null;
        error = null;

        if (!root.TryGetProperty("id", out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = "id ausente";
            return false;
        }

        var value = element.GetString();
        if (!IsValidId(value))
        {
            error = "id inválido";
            return false;
        }

        id = value;
        return true;
    }

    private static bool TryReadFormat(JsonElement root, out string? format, out string? error)
    {
        format = null;
        error = null;

        if (!root.TryGetProperty("format", out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = "format ausente";
            return false;
        }

        var value = element.GetString();
        if (!IsKnownFormat(value))
        {
            error = "formato desconhecido";
            return false;
        }

        format = value;
        return true;
    }

    private static string? ReadText(JsonElement root, string name, int max) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            && element.GetString() is { } text && text.Length <= max
                ? text
                : null;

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
}
