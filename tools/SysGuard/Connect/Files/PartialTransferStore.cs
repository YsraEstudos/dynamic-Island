using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>
/// Parcial de uma transferência que caiu: o <c>.part</c> fica em staging (mesma unidade de Downloads,
/// para o rename continuar atômico) com um sidecar JSON ao lado dizendo quantos bytes já foram
/// verificados. Só serve para retomar com o <b>mesmo</b> par, nome, tamanho e hash — a chave é o hash
/// desses quatro campos.
/// </summary>
internal sealed class PartialTransfer
{
    private readonly string _sidecarPath;

    internal PartialTransfer(string key, string partPath, string sidecarPath, long verifiedBytes)
    {
        Key = key;
        PartPath = partPath;
        _sidecarPath = sidecarPath;
        VerifiedBytes = verifiedBytes;
    }

    public string Key { get; }

    public string PartPath { get; }

    public long VerifiedBytes { get; private set; }

    /// <summary>Grava o avanço no sidecar (chamado em intervalos, não a cada bloco).</summary>
    public bool Save(long verifiedBytes, out string? error)
    {
        error = null;
        VerifiedBytes = Math.Max(0, verifiedBytes);

        try
        {
            string json = WriteSidecar();
            string temporary = _sidecarPath + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, _sidecarPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Delete()
    {
        TryDelete(PartPath);
        TryDelete(_sidecarPath);
        TryDelete(_sidecarPath + ".tmp");
    }

    private string WriteSidecar()
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("key", Key);
            writer.WriteNumber("verifiedBytes", VerifiedBytes);
            writer.WriteString("updatedAtUtc", DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar o parcial: " + ex.Message);
        }
    }
}

/// <summary>Guarda os parciais de transferência dentro da pasta de staging de Downloads.</summary>
internal sealed class PartialTransferStore
{
    public const string SidecarSuffix = ".partial.json";
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    private readonly string _directory;
    private readonly TimeSpan _ttl;

    public PartialTransferStore(string stagingDirectory, TimeSpan? ttl = null)
    {
        _directory = stagingDirectory ?? throw new ArgumentNullException(nameof(stagingDirectory));
        _ttl = ttl ?? DefaultTtl;
    }

    public string Directory => _directory;

    /// <summary>Chave estável da retomada: par + nome + tamanho + hash do arquivo.</summary>
    public static string ComputeKey(string peerId, string fileName, long size, string sha256)
    {
        string material = (peerId ?? string.Empty) + "|" + (fileName ?? string.Empty) + "|" + size + "|"
                          + (sha256 ?? string.Empty).ToLowerInvariant();

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant()[..32];
    }

    /// <summary>Abre um parcial existente e ainda válido (tamanho em disco igual ao verificado).</summary>
    public PartialTransfer? Find(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        string partPath = Path.Combine(_directory, key + ".part");
        string sidecar = Path.Combine(_directory, key + SidecarSuffix);

        try
        {
            if (!File.Exists(partPath) || !File.Exists(sidecar)) return null;
            if (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(sidecar) > _ttl)
            {
                TryDelete(partPath);
                TryDelete(sidecar);
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(sidecar));
            var root = document.RootElement;
            if (!root.TryGetProperty("verifiedBytes", out var bytesElement) || !bytesElement.TryGetInt64(out long verified))
                return null;

            long onDisk = new FileInfo(partPath).Length;
            if (verified < 0 || verified != onDisk) return null;

            return new PartialTransfer(key, partPath, sidecar, verified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ConnectLog.Warn("Connect: parcial ilegível, ignorado: " + ex.Message);
            return null;
        }
    }

    /// <summary>Cria um parcial novo (arquivo vazio) e devolve o registro.</summary>
    public bool TryCreate(string key, out PartialTransfer? partial, out string? error)
    {
        partial = null;
        error = null;

        if (string.IsNullOrWhiteSpace(key)) { error = "chave vazia"; return false; }

        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            string partPath = Path.Combine(_directory, key + ".part");
            string sidecar = Path.Combine(_directory, key + SidecarSuffix);

            File.WriteAllBytes(partPath, []);
            File.WriteAllText(sidecar, "{}", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            partial = new PartialTransfer(key, partPath, sidecar, 0);
            return partial.Save(0, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Apaga parciais vencidos. Devolve quantos saíram.</summary>
    public int CleanupExpired()
    {
        try
        {
            if (!System.IO.Directory.Exists(_directory)) return 0;

            int removed = 0;
            foreach (var sidecar in System.IO.Directory.EnumerateFiles(_directory, "*" + SidecarSuffix))
            {
                if (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(sidecar) <= _ttl) continue;

                TryDelete(sidecar);
                TryDelete(sidecar[..^SidecarSuffix.Length] + ".part");
                removed++;
            }

            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: limpeza de parciais falhou: " + ex.Message);
            return 0;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar o parcial: " + ex.Message);
        }
    }
}
