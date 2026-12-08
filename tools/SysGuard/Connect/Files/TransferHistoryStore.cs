using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>Uma linha do histórico de transferências (sem conteúdo: só metadados).</summary>
internal sealed record TransferRecord
{
    public required string TransferId { get; init; }

    public required string PeerId { get; init; }

    /// <summary><c>incoming</c> ou <c>outgoing</c>.</summary>
    public required string Direction { get; init; }

    public required string FileName { get; init; }

    public long Size { get; init; }

    public long VerifiedBytes { get; init; }

    public required string State { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public DateTimeOffset? FinishedAtUtc { get; init; }

    public string? LocalPath { get; init; }

    public string? ErrorCode { get; init; }

    public static string DirectionIncoming => "incoming";

    public static string DirectionOutgoing => "outgoing";
}

/// <summary>
/// Histórico em JSONL (uma linha por transferência) sob <c>%LocalAppData%\SysGuard\Connect</c>.
/// Acrescentar é barato; rotaciona em 2 MiB. Linha corrompida é ignorada — histórico não pode derrubar
/// a UI.
/// </summary>
internal sealed class TransferHistoryStore
{
    public const string FileName = "transfers.jsonl";
    public const long MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxLineBytes = 4096;

    private readonly string _path;
    private readonly object _gate = new();

    public TransferHistoryStore(string? directory = null) =>
        _path = Path.Combine(directory ?? ConnectPaths.Root, FileName);

    public string FilePath => _path;

    /// <summary>Acrescenta uma linha. Devolve false (e o motivo) quando não foi possível gravar.</summary>
    public bool Append(TransferRecord record, out string? error)
    {
        ArgumentNullException.ThrowIfNull(record);
        error = null;

        string line;
        try
        {
            line = Serialize(record);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            error = "registro inválido: " + ex.Message;
            return false;
        }

        if (line.Length > MaxLineBytes)
        {
            error = "registro grande demais";
            return false;
        }

        lock (_gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                RotateIfNeeded();
                File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
                ConnectLog.Warn("Connect: não foi possível gravar o histórico: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>Lê até <paramref name="max"/> registros mais recentes, pulando linhas inválidas.</summary>
    public IReadOnlyList<TransferRecord> ReadRecent(int max = 200)
    {
        if (max <= 0) return [];

        lock (_gate)
        {
            if (!File.Exists(_path)) return [];

            var records = new List<TransferRecord>();
            try
            {
                foreach (var line in File.ReadLines(_path))
                {
                    var record = TryParse(line);
                    if (record is not null) records.Add(record);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: não foi possível ler o histórico: " + ex.Message);
                return [];
            }

            return records.Count <= max ? records : records.GetRange(records.Count - max, max);
        }
    }

    /// <summary>Remove um registro pelo id (não apaga arquivo). Reescreve o arquivo atomicamente.</summary>
    public bool Remove(string transferId, out bool removed)
    {
        removed = false;
        if (string.IsNullOrWhiteSpace(transferId)) return false;

        lock (_gate)
        {
            if (!File.Exists(_path)) return true;

            var kept = new List<string>();
            bool found = false;
            try
            {
                foreach (var line in File.ReadLines(_path))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.Length > MaxLineBytes) continue;

                    var record = TryParse(line);
                    if (record is not null && string.Equals(record.TransferId, transferId, StringComparison.Ordinal))
                    {
                        found = true;
                        continue;
                    }

                    kept.Add(line);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: não foi possível ler o histórico para remover: " + ex.Message);
                return false;
            }

            if (!found)
            {
                removed = false;
                return true;
            }

            string temporary = _path + ".tmp";
            try
            {
                File.WriteAllLines(temporary, kept, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporary, _path, overwrite: true);
                removed = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: não foi possível gravar o histórico: " + ex.Message);
                try
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // Fica para a próxima.
                }

                return false;
            }
        }
    }
    public bool Clear()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: não foi possível limpar o histórico: " + ex.Message);
                return false;
            }
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < MaxFileBytes) return;

        try
        {
            string old = _path + ".1";
            if (File.Exists(old)) File.Delete(old);
            File.Move(_path, old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Se não der para rotacionar, segue anexando.
        }
    }

    private static string Serialize(TransferRecord record)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("transferId", record.TransferId);
            writer.WriteString("peerId", record.PeerId);
            writer.WriteString("direction", record.Direction);
            writer.WriteString("fileName", record.FileName);
            writer.WriteNumber("size", record.Size);
            writer.WriteNumber("verifiedBytes", record.VerifiedBytes);
            writer.WriteString("state", record.State);
            writer.WriteString("startedAtUtc", Iso(record.StartedAtUtc));
            if (record.FinishedAtUtc is { } finished) writer.WriteString("finishedAtUtc", Iso(finished));
            if (record.LocalPath is { Length: > 0 }) writer.WriteString("localPath", record.LocalPath);
            if (record.ErrorCode is { Length: > 0 }) writer.WriteString("errorCode", record.ErrorCode);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static TransferRecord? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxLineBytes) return null;

        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? id = ReadString(root, "transferId");
            string? peer = ReadString(root, "peerId");
            string? direction = ReadString(root, "direction");
            string? fileName = ReadString(root, "fileName");
            string? state = ReadString(root, "state");
            string? started = ReadString(root, "startedAtUtc");
            if (id is null || peer is null || direction is null || fileName is null || state is null || started is null)
                return null;

            if (!DateTimeOffset.TryParse(started, out var startedAt)) return null;

            DateTimeOffset? finishedAt = null;
            if (ReadString(root, "finishedAtUtc") is { } finished && DateTimeOffset.TryParse(finished, out var parsed))
                finishedAt = parsed;

            return new TransferRecord
            {
                TransferId = id,
                PeerId = peer,
                Direction = direction,
                FileName = fileName,
                Size = ReadLong(root, "size"),
                VerifiedBytes = ReadLong(root, "verifiedBytes"),
                State = state,
                StartedAtUtc = startedAt,
                FinishedAtUtc = finishedAt,
                LocalPath = ReadString(root, "localPath"),
                ErrorCode = ReadString(root, "errorCode"),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long ReadLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long parsed)
            ? parsed
            : 0;

    private static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
