using System.Buffers;
using System.Diagnostics;

namespace SysGuard.Connect;

/// <summary>Como uma transferência terminou.</summary>
internal enum TransferOutcome
{
    Completed,
    Rejected,
    Failed,

    /// <summary>O transporte caiu no meio: dá para retomar (o parcial do receptor é preservado).</summary>
    Interrupted,
    Canceled,
}

internal sealed record TransferResult(TransferOutcome Outcome, string? LocalPath, long Bytes, string? Error, string? FileName)
{
    public bool Ok => Outcome == TransferOutcome.Completed;
}

/// <summary>
/// Conduz uma transferência de um arquivo sobre um canal já autenticado: oferta → aceite → blocos →
/// fim → confirmação. O receptor grava em staging e só publica depois do hash; o emissor só considera
/// concluído quando recebe <c>COMMIT</c>. Qualquer falha manda <c>CANCEL</c> e não deixa arquivo final.
/// </summary>
internal static class FileTransferDriver
{
    /// <summary>Emissor: oferta o arquivo, manda os blocos e espera a confirmação do receptor.</summary>
    public static async Task<TransferResult> SendAsync(
        IPeerTransport transport,
        FileSender sender,
        string peerId,
        TransferHistoryStore? history = null,
        IProgress<long>? progress = null,
        CancellationToken token = default,
        Func<bool>? canSend = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(sender);

        const string PermissionRevoked = "envio de arquivos desautorizado";
        if (canSend?.Invoke() == false)
            return new TransferResult(TransferOutcome.Rejected, null, 0, PermissionRevoked, sender.FileName);

        var started = DateTimeOffset.UtcNow;
        long lastAuthorization = Stopwatch.GetTimestamp();
        long sent = 0;
        string transferId = sender.TransferId;

        try
        {
            await transport.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(sender.Offer), token).ConfigureAwait(false);

            var (status, frame, readError) = await ReadAsync(transport, token).ConfigureAwait(false);
            if (status != ConnectFrameStatus.Frame || frame is null)
            {
                // Sem resposta = o canal caiu antes do aceite: dá para reoferecer.
                Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, 0,
                    "failed", started, null, "transport");
                return FailInterrupted("sem resposta à oferta: " + (readError ?? status.ToString()), 0);
            }

            if (frame.Kind == ConnectKinds.TransferReject)
            {
                var reason = ReadReason(frame.PayloadJson) ?? "recusado pelo outro lado";
                Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, 0,
                    "rejected", started, null, "rejected");
                return new TransferResult(TransferOutcome.Rejected, null, 0, reason, sender.FileName);
            }

            if (frame.Kind != ConnectKinds.TransferAccept)
                return Fail("resposta inesperada à oferta: " + frame.Kind);
            if (!FileTransferProtocol.TryParseAccept(frame.PayloadJson, out var acceptId, out long resumeOffset, out bool useBulk, out var acceptError))
                return await FailAndCancelAsync(transport, transferId, "aceite inválido: " + acceptError, bulkStarted: false, token).ConfigureAwait(false);

            // O aceite tem que ser DESTA transferência: aceitar outra coisa é erro do outro lado.
            if (!string.Equals(acceptId, transferId, StringComparison.Ordinal))
                return await FailAndCancelAsync(transport, transferId, "aceite de outra transferência", bulkStarted: false, token).ConfigureAwait(false);

            if (!sender.TryOpen(resumeOffset, out var openError))
                return await FailAndCancelAsync(transport, transferId, openError ?? "não foi possível abrir o arquivo", useBulk, token).ConfigureAwait(false);

            sent = resumeOffset;
            int index = 0;
            long lastProgress = Stopwatch.GetTimestamp();
            progress?.Report(sent);

            void ReportProgress(bool finished = false)
            {
                if (progress is null) return;
                if (!finished && Stopwatch.GetElapsedTime(lastProgress) < TimeSpan.FromMilliseconds(150)) return;
                lastProgress = Stopwatch.GetTimestamp();
                progress.Report(sent);
            }

            if (useBulk && transport is IBulkTransport bulk)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(sender.ChunkBytes);
                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!StillAuthorized(canSend, ref lastAuthorization))
                            return await FailAndCancelAsync(transport, transferId, PermissionRevoked, true, token).ConfigureAwait(false);
                        if (!sender.TryReadNext(buffer.AsSpan(0, sender.ChunkBytes), out int read, out var readError2))
                            return await FailAndCancelAsync(transport, transferId, readError2 ?? "falha ao ler o arquivo", useBulk, token).ConfigureAwait(false);
                        if (read == 0) break;

                        await bulk.WriteBulkAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        sent += read;
                        ReportProgress();
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

                await bulk.WriteBulkEndAsync(token).ConfigureAwait(false);
            }
            else
            {
                while (true)
                {
                    if (!StillAuthorized(canSend, ref lastAuthorization))
                        return await FailAndCancelAsync(transport, transferId, PermissionRevoked, false, token).ConfigureAwait(false);
                    if (!sender.TryReadNext(out var data, out var readError2))
                        return await FailAndCancelAsync(transport, transferId, readError2 ?? "falha ao ler o arquivo", useBulk, token).ConfigureAwait(false);
                    if (data is null) break;

                    var payload = FileTransferProtocol.BuildChunk(transferId, index++, sent, data);
                    await transport.SendAsync(ConnectKinds.Chunk, payload, token).ConfigureAwait(false);
                    sent += data.Length;
                    ReportProgress();
                }
            }

            ReportProgress(finished: true);
            if (canSend?.Invoke() == false)
                return await FailAndCancelAsync(transport, transferId, PermissionRevoked, false, token).ConfigureAwait(false);

            await transport.SendAsync(
                ConnectKinds.FileEnd,
                FileTransferProtocol.BuildFileEnd(transferId, sent, sender.Sha256),
                token).ConfigureAwait(false);

            var (finalStatus, finalFrame, finalError) = await ReadAsync(transport, token).ConfigureAwait(false);
            if (finalStatus == ConnectFrameStatus.Frame && finalFrame?.Kind == ConnectKinds.FileCommit)
            {
                Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, sent,
                    "completed", started, null, null);
                return new TransferResult(TransferOutcome.Completed, null, sent, null, sender.FileName);
            }

            if (finalStatus != ConnectFrameStatus.Frame || finalFrame is null)
                return FailInterrupted("canal caiu antes da confirmação: " + (finalError ?? finalStatus.ToString()), sent);

            string error = finalFrame.Kind == ConnectKinds.FileCancel
                ? ReadReason(finalFrame.PayloadJson) ?? "cancelado pelo receptor"
                : finalError ?? "sem confirmação do receptor";

            Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, sent,
                "failed", started, null, "failed");
            return new TransferResult(TransferOutcome.Failed, null, sent, error, sender.FileName);
        }
        catch (OperationCanceledException)
        {
            await TryCancelAsync(transport, transferId, "cancelado").ConfigureAwait(false);
            Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, sent,
                "canceled", started, null, "canceled");
            return new TransferResult(TransferOutcome.Canceled, null, sent, "cancelado", sender.FileName);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (ex is IOException or ObjectDisposedException) TryCancelAsync(transport, transferId, "transporte caiu").GetAwaiter().GetResult();
            Record(history, peerId, TransferRecord.DirectionOutgoing, transferId, sender.FileName, sender.Size, sent,
                "failed", started, null, "transport");
            return new TransferResult(TransferOutcome.Interrupted, null, sent, ex.Message, sender.FileName);
        }
    }

    /// <summary>Receptor: lê a oferta e delega para <see cref="ReceiveOfferedAsync"/>.</summary>
    public static async Task<TransferResult> ReceiveAsync(
        IPeerTransport transport,
        string downloadFolder,
        string peerId,
        Func<TransferOffer, bool>? accept = null,
        TransferHistoryStore? history = null,
        IProgress<long>? progress = null,
        CancellationToken token = default,
        PartialTransferStore? partials = null)
    {
        ArgumentNullException.ThrowIfNull(transport);

        var started = DateTimeOffset.UtcNow;
        try
        {
            var (status, frame, readError) = await ReadAsync(transport, token).ConfigureAwait(false);
            if (status != ConnectFrameStatus.Frame || frame is null || frame.Kind != ConnectKinds.TransferOffer)
                return new TransferResult(TransferOutcome.Failed, null, 0,
                    "esperava oferta: " + (readError ?? frame?.Kind ?? status.ToString()), null);

            if (!FileTransferProtocol.TryParseOffer(frame.PayloadJson, out var offer, out var offerError) || offer is null)
            {
                await TryRejectAsync(transport, "invalido").ConfigureAwait(false);
                return new TransferResult(TransferOutcome.Failed, null, 0, "oferta inválida: " + offerError, null);
            }

            return await ReceiveOfferedAsync(transport, offer, downloadFolder, peerId, accept, history, progress, started, token, partials)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new TransferResult(TransferOutcome.Failed, null, 0, ex.Message, null);
        }
    }

    /// <summary>
    /// Receptor com a oferta já lida (o agente lê os frames da sessão e entrega a oferta aqui). Confirma
    /// ou recusa, recebe os blocos e só publica depois de conferir tamanho e hash.
    /// </summary>
    public static async Task<TransferResult> ReceiveOfferedAsync(
        IPeerTransport transport,
        TransferOffer offer,
        string downloadFolder,
        string peerId,
        Func<TransferOffer, bool>? accept = null,
        TransferHistoryStore? history = null,
        IProgress<long>? progress = null,
        DateTimeOffset? startedAt = null,
        CancellationToken token = default,
        PartialTransferStore? partials = null,
        Func<bool>? canReceive = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(offer);

        var started = startedAt ?? DateTimeOffset.UtcNow;
        string transferId = offer.TransferId;
        string fileName = offer.FileName;
        long declaredSize = offer.Size;

        try
        {
            if (accept is not null && !accept(offer))
            {
                await TryRejectAsync(transport, "recusado pelo usuario").ConfigureAwait(false);
                Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, 0,
                    "rejected", started, null, "rejected");
                return new TransferResult(TransferOutcome.Rejected, null, 0, "recusado pelo usuário", fileName);
            }

            string? partialKey = partials is null ? null
                : PartialTransferStore.ComputeKey(peerId, offer.FileName, offer.Size, offer.Sha256);
            var partial = partialKey is null ? null : partials?.Find(partialKey);
            long resumeFrom = partial?.VerifiedBytes ?? 0;
            if (!TransferDiskBudget.TryReserve(downloadFolder, Math.Max(0, offer.Size - resumeFrom), out var reservation))
            {
                const string reason = "espaço insuficiente no destino";
                await transport.SendAsync(ConnectKinds.TransferReject, FileTransferProtocol.BuildReject(transferId, reason), token)
                    .ConfigureAwait(false);
                return new TransferResult(TransferOutcome.Rejected, null, 0, reason, fileName);
            }

            using var disk = reservation;
            if (partials is not null && partialKey is not null && partial is null
                && !partials.TryCreate(partialKey, out partial, out var partialError))
            {
                ConnectLog.Warn("Connect: sem parcial para retomar (" + partialError + "); seguindo do zero.");
                partial = null;
            }

            bool useBulk = transport is IBulkTransport;
            await transport.SendAsync(ConnectKinds.TransferAccept, FileTransferProtocol.BuildAccept(transferId, resumeFrom, useBulk), token).ConfigureAwait(false);

            if (!IncomingTransfer.TryCreate(transferId, offer.FileName, offer.Size, offer.Sha256, downloadFolder, out var incoming, out var createError, partial: partial)
                || incoming is null)
            {
                await TryCancelAsync(transport, transferId, createError ?? "nao foi possivel preparar o arquivo").ConfigureAwait(false);
                Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, 0,
                    "failed", started, null, "staging");
                return new TransferResult(TransferOutcome.Failed, null, 0, createError, fileName);
            }

            using (incoming)
            {
                long received = incoming.Received;
                int expectedIndex = 0;
                bool ended = false;
                long lastCheck = Stopwatch.GetTimestamp();


                // Canal cru: os blocos chegam sem JSON; o fim volta a ser mensagem (FILE_END).
                if (useBulk && transport is IBulkTransport bulkTransport)
                {
                    while (true)
                    {
                        byte[]? block;
                        try
                        {
                            block = await bulkTransport.ReadBulkAsync(token).ConfigureAwait(false);
                        }
                        catch (IOException bulkError)
                        {
                            return Interrupt(incoming, history, peerId, started, received, "canal caiu: " + bulkError.Message);
                        }

                        if (block is null) break;
                        if (!StillAuthorized(canReceive, ref lastCheck))
                            return await AbortAsync(transport, incoming, history, peerId, started, received,
                                "recebimento de arquivos desautorizado").ConfigureAwait(false);

                        if (!incoming.TryAppend(block, out var bulkAppendError))
                            return await AbortAsync(transport, incoming, history, peerId, started, received, bulkAppendError ?? "falha ao gravar").ConfigureAwait(false);

                        received += block.Length;
                        disk?.Written(block.Length);
                        progress?.Report(received);
                    }
                }

                while (!ended)
                {
                    var (chunkStatus, chunkFrame, chunkError) = await ReadAsync(transport, token).ConfigureAwait(false);
                    if (chunkStatus != ConnectFrameStatus.Frame || chunkFrame is null)
                        return Interrupt(incoming, history, peerId, started, received,
                            "canal caiu: " + (chunkError ?? chunkStatus.ToString()));

                    switch (chunkFrame.Kind)
                    {
                        case ConnectKinds.Chunk:
                        {
                            if (!FileTransferProtocol.TryParseChunk(chunkFrame.PayloadJson, out var chunk, out var chunkParseError) || chunk is null)
                                return await AbortAsync(transport, incoming, history, peerId, started, received,
                                    "bloco inválido: " + chunkParseError).ConfigureAwait(false);

                            if (!string.Equals(chunk.TransferId, transferId, StringComparison.Ordinal) || chunk.Index != expectedIndex || chunk.Offset != received)
                                return await AbortAsync(transport, incoming, history, peerId, started, received, "bloco fora de ordem").ConfigureAwait(false);

                            if (!StillAuthorized(canReceive, ref lastCheck))
                                return await AbortAsync(transport, incoming, history, peerId, started, received,
                                    "recebimento de arquivos desautorizado").ConfigureAwait(false);

                            if (!incoming.TryAppend(chunk.Data, out var appendError))
                                return await AbortAsync(transport, incoming, history, peerId, started, received, appendError ?? "falha ao gravar").ConfigureAwait(false);

                            received += chunk.Data.Length;
                            disk?.Written(chunk.Data.Length);
                            expectedIndex++;
                            progress?.Report(received);
                            break;
                        }

                        case ConnectKinds.FileEnd:
                        {
                            if (!FileTransferProtocol.TryParseFileEnd(chunkFrame.PayloadJson, out var end, out var endError) || end is null)
                                return await AbortAsync(transport, incoming, history, peerId, started, received,
                                    "fim inválido: " + endError).ConfigureAwait(false);

                            if (!string.Equals(end.TransferId, transferId, StringComparison.Ordinal)
                                || end.TotalBytes != received
                                || !string.Equals(end.Sha256, offer.Sha256, StringComparison.Ordinal))
                            {
                                return await AbortAsync(transport, incoming, history, peerId, started, received,
                                    "manifesto do fim não confere com a oferta").ConfigureAwait(false);
                            }

                            ended = true;
                            break;
                        }

                        case ConnectKinds.FileCancel:
                            incoming.Cancel(ReadReason(chunkFrame.PayloadJson));
                            Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, received,
                                "canceled", started, null, "canceled");
                            return new TransferResult(TransferOutcome.Canceled, null, received,
                                ReadReason(chunkFrame.PayloadJson) ?? "cancelado", fileName);

                        default:
                            return await AbortAsync(transport, incoming, history, peerId, started, received,
                                "mensagem inesperada: " + chunkFrame.Kind).ConfigureAwait(false);
                    }
                }

                if (!incoming.TryComplete(out var finalPath, out var completeError, canReceive))
                    return await AbortAsync(transport, incoming, history, peerId, started, received,
                        completeError ?? "não foi possível concluir").ConfigureAwait(false);

                await transport.SendAsync(ConnectKinds.FileCommit, FileTransferProtocol.BuildCommit(transferId), token).ConfigureAwait(false);
                Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, received,
                    "completed", started, finalPath, null);
                return new TransferResult(TransferOutcome.Completed, finalPath, received, null, fileName);
            }
        }
        catch (OperationCanceledException)
        {
            await TryCancelAsync(transport, transferId, "cancelado").ConfigureAwait(false);
            Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, 0,
                "canceled", started, null, "canceled");
            return new TransferResult(TransferOutcome.Canceled, null, 0, "cancelado", fileName);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            await TryCancelAsync(transport, transferId, "transporte caiu").ConfigureAwait(false);
            Record(history, peerId, TransferRecord.DirectionIncoming, transferId, fileName, declaredSize, 0,
                "failed", started, null, "transport");
            return new TransferResult(TransferOutcome.Failed, null, 0, ex.Message, fileName);
        }
    }

    private static bool StillAuthorized(Func<bool>? check, ref long lastCheck)
    {
        if (check is null || Stopwatch.GetElapsedTime(lastCheck) < TimeSpan.FromMilliseconds(250)) return true;
        lastCheck = Stopwatch.GetTimestamp();
        return check();
    }

    /// <summary>
    /// Lê o próximo frame ignorando PING (respondendo PONG): o link faz heartbeat no mesmo canal, e a
    /// transferência não pode confundir o PONG com um bloco.
    /// </summary>
    private static async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReadAsync(
        IPeerTransport transport,
        CancellationToken token)
    {
        while (true)
        {
            var result = await transport.ReceiveAsync(token).ConfigureAwait(false);
            if (result.Status != ConnectFrameStatus.Frame || result.Frame is null) return result;
            // PONG só chega como resposta ao nosso PING: ignora. PING é respondido para o link não cair.
            if (result.Frame.Kind == ConnectKinds.Pong) continue;
            if (result.Frame.Kind != ConnectKinds.Ping) return result;

            try
            {
                await transport.SendAsync(ConnectKinds.Pong, null, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return (ConnectFrameStatus.EndOfStream, null, "canal caiu");
            }
        }
    }
    /// <summary>Quantas vezes o emissor reoferece quando o canal cai no meio.</summary>
    internal sealed record RetryOptions
    {
        public int MaxAttempts { get; init; } = 3;

        public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// Envia com reoferta automática: se o canal cair (<see cref="TransferOutcome.Interrupted"/>), espera o
    /// backoff, pede um canal novo ao delegado e reoferece o **mesmo arquivo** — o receptor retoma do
    /// parcial verificado e a transferência termina sem começar do zero.
    ///
    /// Não repete recusa, cancelamento nem erro de protocolo: só queda de transporte.
    /// </summary>
    public static async Task<TransferResult> SendWithRetryAsync(
        Func<int, CancellationToken, Task<IPeerTransport?>> connect,
        FileSender sender,
        string peerId,
        TransferHistoryStore? history = null,
        IProgress<long>? progress = null,
        RetryOptions? options = null,
        CancellationToken token = default,
        Func<bool>? canSend = null)
    {
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(sender);

        var settings = options ?? new RetryOptions();
        int attempts = Math.Clamp(settings.MaxAttempts, 1, 10);
        TransferResult? last = null;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();

            IPeerTransport? transport = null;
            try
            {
                transport = await connect(attempt, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                last = new TransferResult(TransferOutcome.Interrupted, null, 0, ex.Message, sender.FileName);
            }

            if (last is null)
            {
                if (transport is null)
                {
                    last = new TransferResult(TransferOutcome.Interrupted, null, 0, "sem canal para o par", sender.FileName);
                }
                else
                {
                    using (transport)
                    {
                        last = await SendAsync(transport, sender, peerId, history, progress, token, canSend).ConfigureAwait(false);
                    }
                }
            }

            if (last.Ok || last.Outcome != TransferOutcome.Interrupted) return last;
            if (attempt >= attempts) break;

            ConnectLog.Info($"Connect: envio interrompido (tentativa {attempt}/{attempts}); retomando em {settings.Backoff.TotalSeconds:0.#} s.");
            await Task.Delay(settings.Backoff, token).ConfigureAwait(false);
            last = null;
        }

        return last ?? new TransferResult(TransferOutcome.Failed, null, 0, "envio não iniciado", sender.FileName);
    }
    /// <summary>Transporte caiu: guarda o parcial verificado para retomar depois (sem CANCEL).</summary>
    private static TransferResult Interrupt(
        IncomingTransfer incoming,
        TransferHistoryStore? history,
        string peerId,
        DateTimeOffset started,
        long received,
        string reason)
    {
        incoming.KeepPartial();
        Record(history, peerId, TransferRecord.DirectionIncoming, incoming.TransferId, incoming.SafeName, incoming.ExpectedBytes,
            received, "failed", started, null, "interrupted");

        return new TransferResult(TransferOutcome.Interrupted, null, received, reason, incoming.SafeName);
    }

    private static async Task<TransferResult> AbortAsync(
        IPeerTransport transport,
        IncomingTransfer incoming,
        TransferHistoryStore? history,
        string peerId,
        DateTimeOffset started,
        long received,
        string reason)
    {
        incoming.Cancel(reason);
        await TryCancelAsync(transport, incoming.TransferId, reason).ConfigureAwait(false);
        Record(history, peerId, TransferRecord.DirectionIncoming, incoming.TransferId, incoming.SafeName, incoming.ExpectedBytes,
            received, "failed", started, null, "protocol");

        // Erro de protocolo/hash: não retoma (o parcial já foi apagado pelo Cancel).
        return new TransferResult(TransferOutcome.Failed, null, received, reason, incoming.SafeName);
    }

    private static async Task TryCancelAsync(IPeerTransport transport, string transferId, string reason)
    {
        try
        {
            await transport.SendAsync(ConnectKinds.FileCancel, FileTransferProtocol.BuildCancel(transferId, reason), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Aviso best effort: o fechamento do canal já comunica o fim.
        }
    }

    private static async Task TryRejectAsync(IPeerTransport transport, string reason)
    {
        try
        {
            await transport.SendAsync(ConnectKinds.TransferReject, FileTransferProtocol.BuildReject("00000000", reason), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Aviso best effort: sem resposta, o emissor cai no timeout.
        }
    }

    private static TransferResult Fail(string error) => new(TransferOutcome.Failed, null, 0, error, null);

    /// <summary>
    /// Falha do emissor **depois do aceite**: avisa o receptor com CANCEL. Sem isso ele fica esperando
    /// blocos para sempre quando o arquivo some ou fica ilegível antes do primeiro bloco.
    /// </summary>
    private static async Task<TransferResult> FailAndCancelAsync(
        IPeerTransport transport,
        string transferId,
        string reason,
        bool bulkStarted,
        CancellationToken token)
    {
        // Se o receptor está no modo de blocos crus, ele precisa ver o FIM antes de voltar a ler mensagem —
        // senão o CANCEL em JSON seria interpretado como cabeçalho de bloco e a sessão travaria.
        if (bulkStarted && transport is IBulkTransport bulk)
        {
            try
            {
                await bulk.WriteBulkEndAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Canal já caiu: o CANCEL abaixo também não vai.
            }
        }

        await TryCancelAsync(transport, transferId, reason).ConfigureAwait(false);
        return new TransferResult(TransferOutcome.Failed, null, 0, reason, null);
    }

    /// <summary>Falha de transporte: o parcial do receptor fica valendo, então vale retomar.</summary>
    private static TransferResult FailInterrupted(string error, long sent) =>
        new(TransferOutcome.Interrupted, null, sent, error, null);

    private static string? ReadReason(string? payload) =>
        FileTransferProtocol.TryParseDecision(payload, out _, out var reason, out _) ? reason : null;

    private static void Record(
        TransferHistoryStore? history,
        string peerId,
        string direction,
        string transferId,
        string fileName,
        long size,
        long verified,
        string state,
        DateTimeOffset started,
        string? path,
        string? errorCode)
    {
        if (history is null) return;

        history.Append(new TransferRecord
        {
            TransferId = transferId,
            PeerId = peerId,
            Direction = direction,
            FileName = fileName,
            Size = size,
            VerifiedBytes = verified,
            State = state,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            LocalPath = path,
            ErrorCode = errorCode,
        }, out _);
    }
}
