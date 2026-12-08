using System.Security.Cryptography;

namespace SysGuard.Connect;

internal enum TransferState
{
    Pending,
    Running,
    Verifying,
    Completed,
    Failed,
    Canceled,
}

/// <summary>
/// Recebimento de um arquivo: escreve em staging, conta os bytes, calcula SHA-256 incremental e só
/// publica em Downloads depois de conferir tamanho e hash. Nada de arquivo final parcial: qualquer
/// falha (hash errado, estouro de tamanho, cancelamento) apaga o <c>.part</c>.
///
/// Com um <see cref="PartialTransfer"/> ele **retoma** um parcial verificado: reabre o <c>.part</c>,
/// recalcula o hash já gravado e continua de onde parou. Parcial só sobrevive quando o transporte cai
/// (<see cref="KeepPartial"/>); erro de protocolo ou hash apaga.
/// </summary>
internal sealed class IncomingTransfer : IDisposable
{
    public const long DefaultMaxBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>De quanto em quanto o sidecar do parcial é atualizado (evita escrever a cada bloco).</summary>
    private const long SaveIntervalBytes = 4L * 1024 * 1024;

    private readonly StagingFile _file;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly long _expectedBytes;
    private readonly string? _expectedSha256;
    private readonly long _maxBytes;
    private readonly PartialTransfer? _partial;
    private long _received;
    private long _lastSaved;
    private bool _keepPartial;
    private bool _finished;
    private bool _disposed;

    private IncomingTransfer(
        string transferId,
        StagingFile file,
        long expectedBytes,
        string? expectedSha256,
        long maxBytes,
        PartialTransfer? partial,
        long received)
    {
        TransferId = transferId;
        _file = file;
        _expectedBytes = expectedBytes;
        _expectedSha256 = expectedSha256;
        _maxBytes = maxBytes;
        _partial = partial;
        _received = received;
        _lastSaved = received;
        State = TransferState.Running;
    }

    public string TransferId { get; }

    public TransferState State { get; private set; }

    public long Received => _received;

    public long ExpectedBytes => _expectedBytes;

    public string SafeName => _file.SafeName;

    public static bool TryCreate(
        string transferId,
        string remoteName,
        long expectedBytes,
        string? expectedSha256Hex,
        string downloadFolder,
        out IncomingTransfer? transfer,
        out string? error,
        long maxBytes = DefaultMaxBytes,
        PartialTransfer? partial = null)
    {
        transfer = null;
        error = null;

        if (string.IsNullOrWhiteSpace(transferId) || transferId.Length > 64)
        {
            error = "identificador de transferência inválido";
            return false;
        }

        if (expectedBytes < 0 || expectedBytes > maxBytes)
        {
            error = "tamanho declarado fora do limite";
            return false;
        }

        if (expectedSha256Hex is { Length: > 0 } && !IsHex64(expectedSha256Hex))
        {
            error = "hash SHA-256 inválido";
            return false;
        }

        string? expectedSha = expectedSha256Hex is { Length: 64 } ? expectedSha256Hex.ToLowerInvariant() : null;

        // Retomada: valida o parcial e reabre o .part existente.
        if (partial is not null)
        {
            if (partial.VerifiedBytes > expectedBytes)
            {
                error = "parcial maior que o arquivo declarado";
                return false;
            }

            if (!StagingFile.TryOpenExisting(partial.PartPath, downloadFolder, remoteName, out var existing, out var openError)
                || existing is null)
            {
                error = openError ?? "não foi possível reabrir o parcial";
                return false;
            }

            var transfer2 = new IncomingTransfer(transferId, existing, expectedBytes, expectedSha, maxBytes, partial, partial.VerifiedBytes);
            if (!transfer2.SeedHashFromPartial(out var seedError))
            {
                existing.KeepOnDispose = false;
                existing.Dispose();
                error = seedError;
                return false;
            }

            transfer = transfer2;
            ConnectLog.Info($"Connect: retomando '{existing.SafeName}' em {partial.VerifiedBytes} bytes.");
            return true;
        }

        if (!StagingFile.TryCreate(downloadFolder, remoteName, out var file, out var fileError) || file is null)
        {
            error = fileError;
            return false;
        }

        transfer = new IncomingTransfer(transferId, file, expectedBytes, expectedSha, maxBytes, partial, 0);
        return true;
    }

    /// <summary>Acrescenta um blob. Recusa estouro do tamanho declarado e do teto do arquivo.</summary>
    public bool TryAppend(ReadOnlySpan<byte> chunk, out string? error)
    {
        error = null;

        if (_disposed || _finished)
        {
            error = "transferência encerrada";
            return false;
        }

        if (chunk.IsEmpty) return true;

        if (_expectedBytes > 0 && _received + chunk.Length > _expectedBytes)
        {
            error = "bytes além do tamanho declarado";
            State = TransferState.Failed;
            return false;
        }

        if (_received + chunk.Length > _maxBytes)
        {
            error = "arquivo acima do limite local";
            State = TransferState.Failed;
            return false;
        }

        if (!_file.TryWrite(chunk, out var writeError))
        {
            error = writeError;
            State = TransferState.Failed;
            return false;
        }

        _hash.AppendData(chunk);
        _received += chunk.Length;
        State = TransferState.Running;

        if (_partial is not null && _received - _lastSaved >= SaveIntervalBytes)
        {
            _partial.Save(_received, out _);
            _lastSaved = _received;
        }

        return true;
    }

    /// <summary>Confere tamanho e hash e publica em Downloads. Falha não deixa arquivo parcial.</summary>
    public bool TryComplete(out string? finalPath, out string? error, Func<bool>? canCommit = null)
    {
        finalPath = null;
        error = null;

        if (_disposed || _finished)
        {
            error = "transferência já encerrada";
            return false;
        }

        State = TransferState.Verifying;

        if (_expectedBytes > 0 && _received != _expectedBytes)
        {
            error = "tamanho recebido difere do declarado";
            State = TransferState.Failed;
            Finish(deleted: true);
            return false;
        }

        string hex = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        if (_expectedSha256 is not null && !string.Equals(hex, _expectedSha256, StringComparison.Ordinal))
        {
            error = "hash SHA-256 não confere";
            State = TransferState.Failed;
            Finish(deleted: true);
            return false;
        }

        if (!_file.TryCommit(out var committed, out var commitError, canCommit))
        {
            error = commitError;
            State = TransferState.Failed;
            Finish(deleted: true);
            return false;
        }

        finalPath = committed;
        State = TransferState.Completed;
        Finish(deleted: true);
        return true;
    }

    /// <summary>Cancelamento explícito: apaga o parcial.</summary>
    public void Cancel(string? reason = null)
    {
        if (_finished) return;

        State = TransferState.Canceled;
        Finish(deleted: true);
        ConnectLog.Info("Connect: transferência cancelada (" + (reason ?? "sem motivo") + "): " + SafeName);
    }

    /// <summary>
    /// O transporte caiu: guarda o parcial verificado para retomar depois. Sem isso o <c>.part</c> sai
    /// junto no Dispose.
    /// </summary>
    public void KeepPartial()
    {
        if (_finished) return;

        // Sem registro de parcial não há como retomar: nesse caso o .part sai mesmo.
        if (_partial is null) return;

        _keepPartial = true;
        _file.KeepOnDispose = true;
        _partial?.Save(_received, out _);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _hash.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Já descartado.
        }

        _file.KeepOnDispose = _keepPartial && !_finished;
        _file.Dispose();
    }

    private void Finish(bool deleted)
    {
        _finished = true;
        if (deleted) _partial?.Delete();
        else _partial?.Save(_received, out _);
    }

    /// <summary>Recalcula o hash dos bytes já gravados no parcial (o hash incremental não é serializável).</summary>
    private bool SeedHashFromPartial(out string? error)
    {
        error = null;
        long remaining = _received;
        if (remaining <= 0) return true;

        try
        {
            using var stream = new FileStream(_partial!.PartPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[64 * 1024];

            while (remaining > 0)
            {
                int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0) break;

                _hash.AppendData(buffer, 0, read);
                remaining -= read;
            }

            if (remaining != 0)
            {
                error = "parcial truncado em disco";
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

    private static bool IsHex64(string value)
    {
        if (value.Length != 64) return false;
        foreach (char character in value)
        {
            if (!char.IsAsciiHexDigit(character)) return false;
        }

        return true;
    }
}
