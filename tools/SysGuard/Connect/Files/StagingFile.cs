namespace SysGuard.Connect;

/// <summary>
/// Arquivo recebido em preparação: escreve num <c>.part</c> dentro de uma pasta de staging criada por
/// nós (na mesma unidade, para o rename ser atômico) e só publica na pasta de Downloads no
/// <see cref="TryCommit"/>. Colisão vira sufixo " (1)", " (2)"; nada é sobrescrito; o <c>.part</c> é
/// apagado em qualquer caminho que não seja a confirmação.
/// </summary>
internal sealed class StagingFile : IDisposable
{
    public const string StagingFolderName = ".guardion-staging";
    private const int MaxCollisionAttempts = 1000;

    private readonly string _downloadFolder;
    private readonly string _safeName;
    private readonly string _partPath;
    private FileStream? _stream;
    private bool _committed;

    /// <summary>Quando true, o .part sobrevive ao Dispose (retomada de transferencia caida).</summary>
    public bool KeepOnDispose { get; set; }

    private StagingFile(string downloadFolder, string safeName, string partPath, FileStream stream)
    {
        _downloadFolder = downloadFolder;
        _safeName = safeName;
        _partPath = partPath;
        _stream = stream;
    }

    public string SafeName => _safeName;

    public string PartPath => _partPath;

    public long Length => _stream?.Length ?? 0;

    public bool IsCommitted => _committed;

    public static string StagingDirectory(string downloadFolder) => Path.Combine(downloadFolder, StagingFolderName);

    /// <summary>Cria o <c>.part</c>. O nome é revalidado aqui: não existe caminho montado a partir dele.</summary>
    public static bool TryCreate(string downloadFolder, string remoteName, out StagingFile? file, out string? error)
    {
        file = null;
        error = null;

        if (string.IsNullOrWhiteSpace(downloadFolder))
        {
            error = "pasta de destino vazia";
            return false;
        }

        if (!RemoteFileName.TryNormalize(remoteName, out string? safeName, out var nameError) || safeName is null)
        {
            error = nameError;
            return false;
        }

        try
        {
            string staging = StagingDirectory(downloadFolder);
            Directory.CreateDirectory(staging);

            // CreateNew falha se já existir qualquer coisa no caminho (inclusive link simbólico).
            string partPath = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".part");
            var stream = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);

            file = new StagingFile(downloadFolder, safeName, partPath, stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Reabre um .part existente (retomada), posicionando no fim para continuar.</summary>
    public static bool TryOpenExisting(string partPath, string downloadFolder, string remoteName, out StagingFile? file, out string? error)
    {
        file = null;
        error = null;

        if (!RemoteFileName.TryNormalize(remoteName, out string? safeName, out var nameError) || safeName is null)
        {
            error = nameError;
            return false;
        }

        try
        {
            if (!File.Exists(partPath))
            {
                error = "parcial nao existe";
                return false;
            }

            // Share.Read: quem retoma ainda precisa reler os bytes já gravados para semear o hash.
            var stream = new FileStream(partPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            stream.Seek(0, SeekOrigin.End);

            file = new StagingFile(downloadFolder, safeName, partPath, stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryWrite(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (_stream is null)
        {
            error = "arquivo já fechado";
            return false;
        }

        try
        {
            _stream.Write(data);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Fecha, força o disco e reserva o nome final com rename atômico (mesma unidade, sem sobrescrever).
    /// Devolve o caminho publicado ou o motivo da falha.
    /// </summary>
    public bool TryCommit(out string? finalPath, out string? error, Func<bool>? canCommit = null)
    {
        finalPath = null;
        error = null;

        if (_committed)
        {
            error = "arquivo já confirmado";
            return false;
        }

        try
        {
            if (_stream is not null)
            {
                _stream.Flush(flushToDisk: true);
                _stream.Dispose();
                _stream = null;
            }

            for (int suffix = 0; suffix < MaxCollisionAttempts; suffix++)
            {
                string candidate = suffix == 0 ? _safeName : RemoteFileName.WithSuffix(_safeName, suffix);
                string target = Path.Combine(_downloadFolder, candidate);

                if (!IsInside(_downloadFolder, target))
                {
                    error = "destino fora da pasta de Downloads";
                    return false;
                }

                if (canCommit?.Invoke() == false)
                {
                    error = "recebimento de arquivos desautorizado";
                    return false;
                }

                try
                {
                    File.Move(_partPath, target, overwrite: false);
                    finalPath = target;
                    _committed = true;
                    return true;
                }
                catch (IOException) when (File.Exists(target))
                {
                    // Colisão: próximo sufixo.
                }
            }

            error = "não foi possível reservar um nome livre";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Confere que o caminho resolvido está mesmo dentro da pasta (nada de escape por "..").</summary>
    internal static bool IsInside(string folder, string path)
    {
        try
        {
            string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        try
        {
            _stream?.Dispose();
        }
        catch (IOException)
        {
            // Fechamento best effort.
        }

        _stream = null;

        if (!_committed && !KeepOnDispose)
        {
            try
            {
                if (File.Exists(_partPath)) File.Delete(_partPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: não foi possível apagar o arquivo temporário: " + ex.Message);
            }
        }

        try
        {
            string staging = StagingDirectory(_downloadFolder);
            if (Directory.Exists(staging) && !Directory.EnumerateFileSystemEntries(staging).Any())
                Directory.Delete(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pasta de staging vazia pode ficar; é limpa na próxima transferência.
        }
    }
}
