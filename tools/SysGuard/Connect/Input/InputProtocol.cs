using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Ponto do movimento remoto, em fração do monitor de destino (0..1).</summary>
internal readonly record struct MovePoint(double X, double Y);

/// <summary>Mensagem de botão do mouse (posição em fração do monitor de destino).</summary>
internal sealed record ButtonMessage(InjectButton Button, bool Down, double X, double Y);

/// <summary>Mensagem de teclado por scancode.</summary>
internal sealed record KeyMessage(int ScanCode, bool Down, bool Extended);

/// <summary>Roda do mouse.</summary>
internal sealed record WheelMessage(int Delta, bool Horizontal);

/// <summary>Lote de movimentos coalescidos: epoch da captura + sequência + pontos.</summary>
internal sealed record MoveBatchMessage(int Epoch, long Seq, IReadOnlyList<MovePoint> Points);

/// <summary>
/// Payloads das mensagens de input (§5.3): JSON UTF-8 pequeno, com teto de pontos por lote e faixa
/// fixa de coordenadas. Validação antes de usar; nada de texto grande ou base64 aqui.
/// </summary>
internal static class InputProtocol
{
    public const int MaxMovePoints = 64;
    public const int MaxScanCode = 0xFF;
    public const int MaxWheelDelta = 2400;

    public static string BuildMoveBatch(int epoch, long seq, IReadOnlyList<MovePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count is < 1 or > MaxMovePoints) throw new ArgumentOutOfRangeException(nameof(points));
        if (epoch < 0) throw new ArgumentOutOfRangeException(nameof(epoch));
        if (seq < 0) throw new ArgumentOutOfRangeException(nameof(seq));

        return BuildJson(writer =>
        {
            writer.WriteNumber("epoch", epoch);
            writer.WriteNumber("seq", seq);
            writer.WriteStartArray("points");
            foreach (var point in points)
            {
                writer.WriteStartObject();
                writer.WriteNumber("x", Math.Round(Math.Clamp(point.X, 0, 1), 5));
                writer.WriteNumber("y", Math.Round(Math.Clamp(point.Y, 0, 1), 5));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    public static bool TryParseMoveBatch(string? payload, out MoveBatchMessage? message, out string? error)
    {
        message = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "epoch", 0, int.MaxValue, out int epoch, out error)) return false;
            if (!TryReadLong(root, "seq", 0, out long seq, out error)) return false;

            if (!root.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
            {
                error = "points ausente";
                return false;
            }

            int count = points.GetArrayLength();
            if (count is < 1 or > MaxMovePoints)
            {
                error = "points fora do limite";
                return false;
            }

            var list = new List<MovePoint>(count);
            foreach (var item in points.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !TryReadCoordinate(item, "x", out double x, out error)
                    || !TryReadCoordinate(item, "y", out double y, out error))
                {
                    return false;
                }

                list.Add(new MovePoint(x, y));
            }

            message = new MoveBatchMessage(epoch, seq, list);
            return true;
        }
    }

    public static string BuildButton(InjectButton button, bool down, double x, double y) =>
        BuildJson(writer =>
        {
            writer.WriteNumber("button", (int)button);
            writer.WriteBoolean("down", down);
            writer.WriteNumber("x", Math.Round(Math.Clamp(x, 0, 1), 5));
            writer.WriteNumber("y", Math.Round(Math.Clamp(y, 0, 1), 5));
        });

    public static bool TryParseButton(string? payload, out ButtonMessage? message, out string? error)
    {
        message = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "button", 0, 4, out int button, out error)) return false;
            if (!TryReadBool(root, "down", out bool down, out error)) return false;
            if (!TryReadCoordinate(root, "x", out double x, out error)) return false;
            if (!TryReadCoordinate(root, "y", out double y, out error)) return false;

            message = new ButtonMessage((InjectButton)button, down, x, y);
            return true;
        }
    }

    public static string BuildKey(int scanCode, bool down, bool extended) =>
        BuildJson(writer =>
        {
            writer.WriteNumber("scanCode", scanCode);
            writer.WriteBoolean("down", down);
            writer.WriteBoolean("extended", extended);
        });

    public static bool TryParseKey(string? payload, out KeyMessage? message, out string? error)
    {
        message = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "scanCode", 1, MaxScanCode, out int scanCode, out error)) return false;
            if (!TryReadBool(root, "down", out bool down, out error)) return false;
            if (!TryReadBool(root, "extended", out bool extended, out error)) return false;

            message = new KeyMessage(scanCode, down, extended);
            return true;
        }
    }

    public static string BuildWheel(int delta, bool horizontal) =>
        BuildJson(writer =>
        {
            writer.WriteNumber("delta", Math.Clamp(delta, -MaxWheelDelta, MaxWheelDelta));
            writer.WriteBoolean("horizontal", horizontal);
        });

    public static bool TryParseWheel(string? payload, out WheelMessage? message, out string? error)
    {
        message = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "delta", -MaxWheelDelta, MaxWheelDelta, out int delta, out error)) return false;
            if (!TryReadBool(root, "horizontal", out bool horizontal, out error)) return false;

            message = new WheelMessage(delta, horizontal);
            return true;
        }
    }

    /// <summary>
    /// Pedido de captura: epoch da sessão + posição inicial em fração do monitor de destino.
    /// <paramref name="force"/> pede a captura mesmo com o destino em tela cheia; quem recebe decide
    /// se aceita e por quanto tempo. O campo só aparece quando é true, então o payload normal não muda.
    /// </summary>
    public static string BuildEnter(int epoch, double x, double y, bool force = false) =>
        BuildJson(writer =>
        {
            if (epoch < 0) throw new ArgumentOutOfRangeException(nameof(epoch));
            writer.WriteNumber("epoch", epoch);
            writer.WriteNumber("x", Math.Round(Math.Clamp(x, 0, 1), 5));
            writer.WriteNumber("y", Math.Round(Math.Clamp(y, 0, 1), 5));
            if (force) writer.WriteBoolean("force", true);
        });

    public static bool TryParseEnter(string? payload, out int epoch, out double x, out double y, out string? error) =>
        TryParseEnter(payload, out epoch, out x, out y, out _, out error);

    public static bool TryParseEnter(string? payload, out int epoch, out double x, out double y, out bool force,
        out string? error)
    {
        epoch = -1;
        x = 0;
        y = 0;
        force = false;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "epoch", 0, int.MaxValue, out epoch, out error)) return false;
            if (!TryReadCoordinate(root, "x", out x, out error)) return false;
            if (!TryReadCoordinate(root, "y", out y, out error)) return false;

            // Opcional: ausente = false (payloads antigos continuam válidos).
            if (root.TryGetProperty("force", out var forceElement))
            {
                if (forceElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "force inválido";
                    return false;
                }

                force = forceElement.GetBoolean();
            }

            return true;
        }
    }

    public static string BuildEnterAck(bool accepted, string? reason = null) =>
        BuildJson(writer =>
        {
            writer.WriteBoolean("accepted", accepted);
            if (!accepted) writer.WriteString("reason", (reason ?? "recusado").Length > 120 ? (reason ?? "recusado")[..120] : reason ?? "recusado");
        });

    public static bool TryParseEnterAck(string? payload, out bool accepted, out string? reason, out string? error)
    {
        accepted = false;
        reason = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadBool(root, "accepted", out accepted, out error)) return false;
            reason = ReadText(root, "reason", 120);
            return true;
        }
    }

    public static string BuildLeave(int epoch, string reason) =>
        BuildJson(writer =>
        {
            writer.WriteNumber("epoch", Math.Max(0, epoch));
            writer.WriteString("reason", reason.Length > 120 ? reason[..120] : reason);
        });

    public static bool TryParseLeave(string? payload, out int epoch, out string? reason, out string? error)
    {
        epoch = 0;
        reason = null;
        if (!TryOpen(payload, out var document, out error)) return false;

        using (document)
        {
            var root = document!.RootElement;
            if (!TryReadInt(root, "epoch", 0, int.MaxValue, out epoch, out error)) return false;
            reason = ReadText(root, "reason", 120);
            return true;
        }
    }

    public static string BuildReleaseAll() => "{}";

    public static string BuildHeartbeat(int epoch, long seq) =>
        BuildJson(writer =>
        {
            writer.WriteNumber("epoch", epoch);
            writer.WriteNumber("seq", seq);
        });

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

    private static string? ReadText(JsonElement root, string name, int max) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            && element.GetString() is { } text && text.Length <= max
                ? text
                : null;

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

    private static bool TryReadLong(JsonElement root, string name, long min, out long value, out string? error)
    {
        value = 0;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt64(out value) || value < min)
        {
            error = name + " inválido";
            return false;
        }

        return true;
    }

    private static bool TryReadBool(JsonElement root, string name, out bool value, out string? error)
    {
        value = false;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = name + " inválido";
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    private static bool TryReadCoordinate(JsonElement root, string name, out double value, out string? error)
    {
        value = 0;
        error = null;

        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number
            || !element.TryGetDouble(out value) || double.IsNaN(value) || double.IsInfinity(value)
            || value < 0 || value > 1)
        {
            error = name + " fora de 0..1";
            return false;
        }

        return true;
    }
}
