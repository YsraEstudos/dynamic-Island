using System.Globalization;
using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Diagnóstico da descoberta em JSON. É escrito à mão, sem serializador por reflexão: o arquivo é
/// pequeno, o formato é estável e assim nada depende de trimming nem de tipos do app para exportar.
/// Nenhum conteúdo sensível entra aqui — nome do computador, endereço privado, contadores e versões.
/// </summary>
internal static class ConnectJson
{
    public const int SchemaVersion = 1;

    public static string Diagnostics(
        string appVersion,
        DiscoveryOptions options,
        bool running,
        IReadOnlyList<DiscoveryInterface> interfaces,
        IReadOnlyList<PeerSnapshot> peers,
        DiscoveryStats stats,
        ConnectSettings settings,
        DateTimeOffset now,
        IReadOnlyList<System.Net.IPEndPoint>? targets = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(interfaces);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(settings);

        var document = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = SchemaVersion,
            ["generatedAtUtc"] = Iso(now),
            ["appVersion"] = appVersion,
            ["device"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = options.DeviceName,
                ["instanceId"] = options.InstanceId.ToString("D"),
                ["os"] = DiscoveryOsNames.Describe(DiscoveryOs.Windows),
                ["port"] = options.Port,
                ["servicePort"] = options.ServicePort,
                ["running"] = running,
                ["announceSeconds"] = Math.Round(options.AnnounceInterval.TotalSeconds, 2),
                ["ttlSeconds"] = Math.Round(options.PresenceTtl.TotalSeconds, 2),
                ["allowLoopback"] = options.AllowLoopback,
                ["targets"] = (targets ?? options.ExtraTargets).Select(endpoint => endpoint.ToString()).ToList(),
            },
            ["settings"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["previewEnabled"] = settings.PreviewEnabled,
                ["consentVersion"] = settings.ConsentVersion,
                ["consentRequired"] = ConnectSettings.CurrentConsentVersion,
                ["keyPath"] = settings.Target,
            },
            ["interfaces"] = interfaces.Select(item => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = item.Name,
                ["description"] = item.Description,
                ["address"] = item.Address.ToString(),
                ["prefix"] = item.PrefixLength,
                ["broadcast"] = item.Broadcast.Equals(System.Net.IPAddress.None) ? null : item.Broadcast.ToString(),
                ["usable"] = item.IsUsable,
                ["reason"] = item.Reason,
            }).ToList<object?>(),
            ["stats"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sent"] = stats.Sent,
                ["received"] = stats.Received,
                ["invalid"] = stats.Invalid,
                ["rejected"] = stats.Rejected,
                ["oversized"] = stats.Oversized,
                ["ownEcho"] = stats.OwnEcho,
                ["peers"] = stats.Peers,
                ["sources"] = stats.Sources,
                ["startedUtc"] = Iso(stats.StartedUtc),
                ["lastSentUtc"] = Iso(stats.LastSentUtc),
                ["lastReceivedUtc"] = Iso(stats.LastReceivedUtc),
                ["lastError"] = stats.LastError,
            },
            ["peers"] = peers.Select(peer => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = peer.Name,
                ["address"] = peer.Address.ToString(),
                ["port"] = peer.Port,
                ["servicePort"] = peer.ServicePort,
                ["instanceId"] = peer.InstanceId.ToString("D"),
                ["appVersion"] = peer.AppVersion,
                ["capabilities"] = peer.CapabilityText,
                ["capabilitiesMask"] = (int)peer.Capabilities,
                ["os"] = peer.OsText,
                ["firstSeenUtc"] = Iso(peer.FirstSeenUtc),
                ["lastSeenUtc"] = Iso(peer.LastSeenUtc),
                ["announceCount"] = peer.AnnounceCount,
            }).ToList<object?>(),
        };

        var builder = new StringBuilder(1024);
        WriteValue(builder, document, 0);
        builder.Append('\n');
        return builder.ToString();
    }

    /// <summary>Grava o JSON em UTF-8 sem BOM; devolve a mensagem de erro quando falha.</summary>
    public static string? TryWriteFile(string path, string json)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    private static string? Iso(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset value) => Iso((DateTimeOffset?)value)!;

    private static void WriteValue(StringBuilder builder, object? value, int depth)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                break;

            case string text:
                WriteString(builder, text);
                break;

            case bool flag:
                builder.Append(flag ? "true" : "false");
                break;

            case int number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;

            case long number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;

            case double number:
                builder.Append(number.ToString("0.##", CultureInfo.InvariantCulture));
                break;

            case IDictionary<string, object?> map:
                WriteObject(builder, map, depth);
                break;

            case IEnumerable<object?> list:
                WriteArray(builder, list, depth);
                break;

            default:
                WriteString(builder, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    private static void WriteObject(StringBuilder builder, IDictionary<string, object?> map, int depth)
    {
        if (map.Count == 0)
        {
            builder.Append("{}");
            return;
        }

        builder.Append('{');
        bool first = true;
        foreach (var pair in map)
        {
            if (!first) builder.Append(',');
            first = false;

            builder.Append('\n').Append(' ', (depth + 1) * 2);
            WriteString(builder, pair.Key);
            builder.Append(": ");
            WriteValue(builder, pair.Value, depth + 1);
        }

        builder.Append('\n').Append(' ', depth * 2).Append('}');
    }

    private static void WriteArray(StringBuilder builder, IEnumerable<object?> list, int depth)
    {
        var items = list as IList<object?> ?? list.ToList();
        if (items.Count == 0)
        {
            builder.Append("[]");
            return;
        }

        builder.Append('[');
        for (int index = 0; index < items.Count; index++)
        {
            if (index > 0) builder.Append(',');

            builder.Append('\n').Append(' ', (depth + 1) * 2);
            WriteValue(builder, items[index], depth + 1);
        }

        builder.Append('\n').Append(' ', depth * 2).Append(']');
    }

    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (char character in text)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < ' ')
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }

        builder.Append('"');
    }
}
