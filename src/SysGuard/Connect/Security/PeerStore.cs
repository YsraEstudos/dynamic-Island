using System.Buffers;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>
/// Autorizações por par, independentes entre si (§5.2 do plano). Parear não autoriza nada: cada
/// capacidade nasce desligada e só o usuário liga. Android não tem autorização de input na v1.
/// </summary>
internal sealed record PeerAuthorizations(
    bool Input = false,
    bool Clipboard = false,
    bool FileReceive = false,
    bool FileSend = false)
{
    public static PeerAuthorizations None { get; } = new();
}

/// <summary>Par confiável salvo em disco. Guarda só material público: SPKI, nome, autorizações.</summary>
internal sealed record PeerRecord
{
    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>SPKI em base64 — permite reconectar sem pedir o certificado antes.</summary>
    public required string SpkiBase64 { get; init; }

    /// <summary>ID em grupos de 4, para o usuário conferir contra o outro dispositivo.</summary>
    public required string Fingerprint { get; init; }

    public ConnectCapability Capabilities { get; init; }

    public PeerAuthorizations Authorizations { get; init; } = PeerAuthorizations.None;

    public required DateTimeOffset PairedAtUtc { get; init; }

    public DateTimeOffset? LastSeenUtc { get; init; }

    public string? LastAddress { get; init; }
}

/// <summary>
/// Lista de pares com pin (<c>peers.json</c> em <c>%LocalAppData%\SysGuard\Connect</c>). Revogar é
/// remover o registro: sem pin, a próxima sessão daquele ID precisa de pareamento de novo. Grava em
/// temporário e troca por <c>File.Move</c>; arquivo corrompido vira lista vazia com aviso, nunca exceção.
/// </summary>
internal sealed class PeerStore
{
    public const int SchemaVersion = 1;
    public const int MaxPeers = 32;
    public const string FileName = "peers.json";

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerRecord> _peers = new(StringComparer.OrdinalIgnoreCase);

    public PeerStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? ConnectPaths.Root, FileName);
        Load();
    }

    public string FilePath => _path;

    public int Count
    {
        get
        {
            lock (_gate) return _peers.Count;
        }
    }

    public IReadOnlyList<PeerRecord> All()
    {
        lock (_gate) return _peers.Values.OrderBy(peer => peer.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public bool TryGet(string id, out PeerRecord? peer)
    {
        lock (_gate) return _peers.TryGetValue(id, out peer);
    }

    public bool IsPaired(string id) => TryGet(id, out _);

    /// <summary>Adiciona ou substitui o par e grava. Devolve false quando não foi possível persistir.</summary>
    public bool Upsert(PeerRecord peer, out string? error)
    {
        ArgumentNullException.ThrowIfNull(peer);
        error = null;

        if (string.IsNullOrWhiteSpace(peer.Id) || peer.Id.Length != 64)
        {
            error = "id de par inválido";
            return false;
        }

        lock (_gate)
        {
            if (!_peers.ContainsKey(peer.Id) && _peers.Count >= MaxPeers)
            {
                error = "limite de " + MaxPeers + " pares atingido";
                return false;
            }

            _peers[peer.Id] = peer with { LastAddress = NormalizeAddress(peer.LastAddress) };
            return Save(out error);
        }
    }

    /// <summary>Revoga o par (encerra a confiança). Devolve true se havia algo para remover e gravou.</summary>
    public bool Remove(string id, out bool removed)
    {
        lock (_gate)
        {
            removed = _peers.Remove(id);
            if (!removed) return true;
            return Save(out _);
        }
    }

    public bool Clear()
    {
        lock (_gate)
        {
            _peers.Clear();
            return Save(out _);
        }
    }

    private void Load()
    {
        string path = _path;
        if (!File.Exists(path)) return;

        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length is 0 or > 512 * 1024)
            {
                ConnectLog.Warn("Connect: peers.json com tamanho inesperado; lista começa vazia.");
                return;
            }

            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("schema", out var schema) || schema.GetInt32() != SchemaVersion) return;
            if (!root.TryGetProperty("peers", out var peers) || peers.ValueKind != JsonValueKind.Array) return;

            foreach (var item in peers.EnumerateArray())
            {
                var peer = ParsePeer(item);
                if (peer is not null && _peers.Count < MaxPeers) _peers[peer.Id] = peer;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ConnectLog.Warn("Connect: peers.json ilegível (" + ex.Message + "); a lista começa vazia.");
            _peers.Clear();
        }
    }

    private static PeerRecord? ParsePeer(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        string? id = ReadString(item, "id");
        string? name = ReadString(item, "name");
        string? spki = ReadString(item, "spki");
        string? fingerprint = ReadString(item, "fingerprint");
        if (id is not { Length: 64 } || name is null || spki is null || fingerprint is null) return null;

        string? pairedAt = ReadString(item, "pairedAtUtc");
        if (pairedAt is null || !DateTimeOffset.TryParse(pairedAt, out var paired)) return null;

        DateTimeOffset? lastSeen = null;
        if (ReadString(item, "lastSeenUtc") is { } lastSeenText && DateTimeOffset.TryParse(lastSeenText, out var parsed))
            lastSeen = parsed;

        var capabilities = item.TryGetProperty("capabilities", out var capabilityValue) && capabilityValue.ValueKind == JsonValueKind.Number
                           && capabilityValue.TryGetUInt16(out ushort capabilityBits)
            ? (ConnectCapability)capabilityBits
            : ConnectCapability.None;

        PeerAuthorizations authorizations = PeerAuthorizations.None;
        if (item.TryGetProperty("authorizations", out var auth) && auth.ValueKind == JsonValueKind.Object)
        {
            authorizations = new PeerAuthorizations(
                ReadBool(auth, "input"),
                ReadBool(auth, "clipboard"),
                ReadBool(auth, "fileReceive"),
                ReadBool(auth, "fileSend"));
        }

        return new PeerRecord
        {
            Id = id,
            DisplayName = name,
            SpkiBase64 = spki,
            Fingerprint = fingerprint,
            Capabilities = capabilities,
            Authorizations = authorizations,
            PairedAtUtc = paired,
            LastSeenUtc = lastSeen,
            LastAddress = NormalizeAddress(ReadString(item, "lastAddress")),
        };
    }

    private bool Save(out string? error)
    {
        error = null;

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", SchemaVersion);
            writer.WriteStartArray("peers");
            foreach (var peer in _peers.Values.OrderBy(value => value.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", peer.Id);
                writer.WriteString("name", peer.DisplayName);
                writer.WriteString("spki", peer.SpkiBase64);
                writer.WriteString("fingerprint", peer.Fingerprint);
                writer.WriteNumber("capabilities", (int)peer.Capabilities);
                writer.WriteStartObject("authorizations");
                writer.WriteBoolean("input", peer.Authorizations.Input);
                writer.WriteBoolean("clipboard", peer.Authorizations.Clipboard);
                writer.WriteBoolean("fileReceive", peer.Authorizations.FileReceive);
                writer.WriteBoolean("fileSend", peer.Authorizations.FileSend);
                writer.WriteEndObject();
                writer.WriteString("pairedAtUtc", peer.PairedAtUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
                if (peer.LastSeenUtc is { } lastSeen)
                    writer.WriteString("lastSeenUtc", lastSeen.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
                if (peer.LastAddress is { Length: > 0 }) writer.WriteString("lastAddress", peer.LastAddress);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        string temporary = _path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllBytes(temporary, buffer.WrittenSpan.ToArray());
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            ConnectLog.Warn("Connect: não foi possível gravar " + _path + ": " + ex.Message);
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Fica para a próxima gravação.
            }

            return false;
        }
    }

    private static string? NormalizeAddress(string? address) =>
        string.IsNullOrWhiteSpace(address) ? null : SecureChannel.NormalizeHost(address);

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
