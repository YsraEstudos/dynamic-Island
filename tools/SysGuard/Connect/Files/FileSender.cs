using System.Security.Cryptography;

namespace SysGuard.Connect;

/// <summary>
/// Lê um arquivo local para enviar: nome saneado, tamanho, SHA-256 e blocos sequenciais. O hash é
/// calculado numa passada antes da oferta — depois dá para combinar com a leitura, mas o manifesto
/// precisa dele.
/// </summary>
internal sealed class FileSender : IDisposable
{
    public const int DefaultChunkBytes = 16 * 1024;

    private readonly string _path;
    private readonly int _chunkBytes;
    private FileStream? _stream;
    private long _offset;
    private bool _disposed;

    private FileSender(string path, string transferId, string fileName, long size, string sha256, int chunkBytes)
    {
        _path = path;
        TransferId = transferId;
        FileName = fileName;
        Size = size;
        Sha256 = sha256;
        _chunkBytes = chunkBytes;
    }

    public string TransferId { get; }

    public string FileName { get; }

    public long Size { get; }

    public string Sha256 { get; }

    public long Offset => _offset;
    public int ChunkBytes => _chunkBytes;

    internal static FileSender FromPreparedArchive(string path, long size, string sha256) =>
        new(path, Guid.NewGuid().ToString("N"), Path.GetFileName(path), size, sha256, DefaultChunkBytes);

    public TransferOffer Offer => new(TransferId, FileName, Size, Sha256);

    /// <summary>Prepara o envio. Recusa pasta, arquivo vazio e arquivo acima do teto do protocolo.</summary>
    public static bool TryCreate(string path, out FileSender? sender, out string? error,
        int chunkBytes = DefaultChunkBytes, CancellationToken token = default)
    {
        sender = null;
        error = null;

        if (chunkBytes is < 1024 or > FileTransferProtocol.MaxChunkBytes)
        {
            error = "tamanho de bloco inválido";
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "arquivo não existe";
                return false;
            }

            if (info.Length <= 0)
            {
                error = "arquivo vazio não é enviado";
                return false;
            }

            if (info.Length > FileTransferProtocol.MaxFileBytes)
            {
                error = "arquivo acima do limite";
                return false;
            }

            if (!RemoteFileName.TryNormalize(info.Name, out string? safeName, out var nameError) || safeName is null)
            {
                error = nameError;
                return false;
            }

            string sha256;
            using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
            {
                byte[] hash = token.CanBeCanceled
                    ? SHA256.HashDataAsync(stream, token).AsTask().GetAwaiter().GetResult()
                    : SHA256.HashData(stream);
                sha256 = Convert.ToHexString(hash).ToLowerInvariant();
            }

            sender = new FileSender(info.FullName, Guid.NewGuid().ToString("N"), safeName, info.Length, sha256, chunkBytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Abre a leitura a partir do começo (ou de um offset, para retomada).</summary>
    public bool TryOpen(long offset, out string? error)
    {
        error = null;

        try
        {
            _stream?.Dispose();
            _stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, _chunkBytes, FileOptions.SequentialScan);
            if (offset < 0 || offset > Size)
            {
                error = "offset fora do arquivo";
                return false;
            }

            _stream.Seek(offset, SeekOrigin.Begin);
            _offset = offset;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Próximo bloco. Devolve null em <paramref name="data"/> no fim do arquivo.</summary>
    public bool TryReadNext(out byte[]? data, out string? error)
    {
        data = null;
        error = null;

        if (_disposed) return false;

        int size = (int)Math.Min(_chunkBytes, Size - _offset);
        if (size <= 0) return true;
        var buffer = new byte[size];
        if (!TryReadNext(buffer, out int read, out error)) return false;
        if (read > 0) data = read == size ? buffer : buffer[..read];
        return true;
    }

    public bool TryReadNext(Span<byte> buffer, out int read, out string? error)
    {
        read = 0;
        error = null;
        if (_disposed) return false;
        try
        {
            _stream ??= new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, _chunkBytes, FileOptions.SequentialScan);
            int size = (int)Math.Min(buffer.Length, Size - _offset);
            if (size <= 0) return true;
            read = _stream.Read(buffer[..size]);
            _offset += read;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Confere que o arquivo não mudou desde a oferta (retomada só vale com fonte intacta).</summary>
    public bool IsSourceUnchanged(out string? error)
    {
        error = null;

        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length != Size)
            {
                error = "arquivo de origem mudou";
                return false;
            }

            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            string current = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(current, Sha256, StringComparison.Ordinal))
            {
                error = "arquivo de origem mudou";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _stream?.Dispose();
        }
        catch (IOException)
        {
            // Fechamento best effort.
        }

        _stream = null;
    }
}
