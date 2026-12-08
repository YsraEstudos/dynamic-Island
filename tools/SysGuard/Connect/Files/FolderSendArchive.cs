using System.IO.Compression;
using System.Security.Cryptography;

namespace SysGuard.Connect;

/// <summary>ZIP temporário de uma pasta. O remetente mantém uma única cópia enquanto o envio pode ser retomado.</summary>
internal sealed class FolderSendArchive : IDisposable
{
    private readonly string _directory;
    internal const string LeaseName = ".lease";
    private FileStream? _lease;
    private FileStream? _archiveLock;
    private long _size;
    private string? _sha256;
    private bool _disposed;

    private FolderSendArchive(string directory, string fileName)
    {
        _directory = directory;
        FilePath = Path.Combine(directory, fileName);
    }

    public string FilePath { get; }

    public FileSender CreateSender()
    {
        ObjectDisposedException.ThrowIf(_archiveLock is null, this);
        return FileSender.FromPreparedArchive(FilePath, _size, _sha256!);
    }

    public static async Task<FolderSendArchive> CreateAsync(string source, string scratchRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = new DirectoryInfo(source);
        if (!folder.Exists) throw new IOException("a pasta de origem não existe");
        CheckLink(folder);

        if (!RemoteFileName.TryNormalize(folder.Name + ".zip", out var fileName, out var nameError) || fileName is null)
            throw new IOException("nome da pasta inválido: " + nameError);

        string relativeScratch = Path.GetRelativePath(folder.FullName, Path.GetFullPath(scratchRoot));
        if (!Path.IsPathRooted(relativeScratch) && relativeScratch != ".."
            && !relativeScratch.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException("escolha uma pasta que não contenha a pasta temporária do Guardion Connect");
        }

        var result = new FolderSendArchive(Path.Combine(scratchRoot, Guid.NewGuid().ToString("N")), fileName);
        try
        {
            Directory.CreateDirectory(result._directory);
            result._lease = new FileStream(Path.Combine(result._directory, LeaseName), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);
            await result.WriteAsync(folder, Path.GetFileNameWithoutExtension(fileName), token).ConfigureAwait(false);
            result._archiveLock = new FileStream(result.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private async Task WriteAsync(DirectoryInfo root, string entryRoot, CancellationToken token)
    {
        await using var output = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        using var writer = new ZipOutput(output, _directory, token);
        using (var zip = new ZipArchive(writer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var pending = new Stack<(DirectoryInfo Directory, string Entry)>();
            pending.Push((root, entryRoot + "/"));
            while (pending.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                CheckLink(next.Directory);
                zip.CreateEntry(next.Entry);
                foreach (var item in next.Directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    CheckLink(item);
                    string entryName = next.Entry + item.Name;
                    if (item is DirectoryInfo child)
                    {
                        pending.Push((child, entryName + "/"));
                        continue;
                    }

                    await using var input = new FileStream(item.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open())
                        await input.CopyToAsync(entry, token).ConfigureAwait(false);
                }
            }
        }

        token.ThrowIfCancellationRequested();
        _size = writer.Length;
        _sha256 = writer.GetSha256();
    }

    private static void CheckLink(FileSystemInfo item)
    {
        if (item.LinkTarget is not null)
            throw new IOException("a pasta contém um link ou uma junção: " + item.Name);
    }

    // O ZIP usa descritores de dados em um stream sem seek e escreve os bytes finais uma só vez.
    private sealed class ZipOutput(Stream target, string scratchDirectory, CancellationToken token) : Stream
    {
        private const int ReservationWindowBytes = 4 * 1024 * 1024;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private TransferDiskBudget? _space;
        private int _windowRemaining;
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() => target.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> data)
        {
            CheckSpace(data.Length);
            target.Write(data);
            _hash.AppendData(data);
            _length += data.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            CheckSpace(data.Length);
            await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            _hash.AppendData(data.Span);
            _length += data.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void CheckSpace(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count > FileTransferProtocol.MaxFileBytes - _length)
                throw new IOException("o ZIP da pasta ultrapassa o limite de envio de 8 GB");

            if (count > _windowRemaining)
            {
                _space?.Dispose();
                int window = Math.Max(count, ReservationWindowBytes);
                if (!TransferDiskBudget.TryReserve(scratchDirectory, window, out _space))
                {
                    window = count;
                    if (!TransferDiskBudget.TryReserve(scratchDirectory, window, out _space))
                        throw new IOException("espaço insuficiente no volume temporário");
                }
                _windowRemaining = window;
            }
            _windowRemaining -= count;
        }

        public string GetSha256() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _space?.Dispose();
                _hash.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _archiveLock?.Dispose();
            _archiveLock = null;
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível remover o ZIP temporário: " + ex.Message);
            return;
        }
        finally { _lease?.Dispose(); }

        try
        {
            File.Delete(Path.Combine(_directory, LeaseName));
            if (Directory.Exists(_directory)) Directory.Delete(_directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível remover o ZIP temporário: " + ex.Message);
        }
    }
}
