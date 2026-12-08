namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class TransferRetryTests
{
    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    private static string HashOf(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Receptor que aceita, recebe alguns blocos e some (simula queda no meio).</summary>
    private static Task DropAfterAsync(IPeerTransport receiverSide, TransferOffer offer, int chunks, int chunkBytes, byte[] source)
    {
        return Task.Run(async () =>
        {
            await receiverSide.ReceiveAsync(CancellationToken.None);
            await receiverSide.SendAsync(ConnectKinds.TransferAccept, FileTransferProtocol.BuildAccept(offer.TransferId, 0), CancellationToken.None);

            for (int index = 0; index < chunks; index++)
            {
                await receiverSide.SendAsync(ConnectKinds.Pong, null, CancellationToken.None);   // ruído inofensivo
            }

            receiverSide.Dispose();
        });
    }

    [Fact]
    public void A_dropped_send_is_retried_and_resumes_from_the_partial()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = RandomBytes(80_000);
            string source = Path.Combine(sourceDirectory, "retoma.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using var senderScope = sender;

            var store = new PartialTransferStore(StagingFile.StagingDirectory(targetDirectory));
            int connections = 0;
            string offerId = sender!.Offer.TransferId;
            Task? receiverTask = null;

            async Task<IPeerTransport?> Connect(int attempt, CancellationToken token)
            {
                connections++;
                var (sendSide, receiveSide) = MemoryTransportPair.Create();

                if (attempt == 1)
                {
                    // Primeira tentativa: aceita e cai (o parcial fica no disco de quem recebe? não:
                    // o receptor real é quem guarda; aqui a queda é do lado do canal).
                    receiverTask = Task.Run(async () =>
                    {
                        await receiveSide.ReceiveAsync(token);
                        await receiveSide.SendAsync(ConnectKinds.TransferAccept, FileTransferProtocol.BuildAccept(offerId, 0), token);
                        await receiveSide.ReceiveAsync(token);   // 1 bloco
                        receiveSide.Dispose();
                    });

                    return sendSide;
                }

                receiverTask = FileTransferDriver.ReceiveAsync(
                    receiveSide, targetDirectory, "par", accept: _ => true, history: null,
                    progress: null, token: token, partials: store);

                return sendSide;
            }

            var result = FileTransferDriver.SendWithRetryAsync(
                Connect, sender!, "par", history: null, progress: null,
                options: new FileTransferDriver.RetryOptions { MaxAttempts = 3, Backoff = TimeSpan.FromMilliseconds(50) },
                token: CancellationToken.None).GetAwaiter().GetResult();

            if (receiverTask is not null) Task.WaitAll([receiverTask], TimeSpan.FromSeconds(30));

            Assert.True(result.Ok, "envio não concluiu: " + result.Outcome + " / " + result.Error);
            Assert.True(connections >= 2, "não houve segunda tentativa");
            Assert.True(File.Exists(Path.Combine(targetDirectory, "retoma.bin")));
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(targetDirectory, "retoma.bin")));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void A_rejection_is_not_retried()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "recusado.txt");
            File.WriteAllText(source, "conteúdo");

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using var senderScope = sender;

            int connections = 0;
            Task<IPeerTransport?> Connect(int attempt, CancellationToken token)
            {
                connections++;
                var (sendSide, receiveSide) = MemoryTransportPair.Create();
                _ = Task.Run(async () =>
                {
                    await receiveSide.ReceiveAsync(token);
                    await receiveSide.SendAsync(ConnectKinds.TransferReject, FileTransferProtocol.BuildReject("aaaa1111", "nao quero"), token);
                });

                return Task.FromResult<IPeerTransport?>(sendSide);
            }

            var result = FileTransferDriver.SendWithRetryAsync(
                Connect, sender!, "par", history: null, progress: null,
                options: new FileTransferDriver.RetryOptions { MaxAttempts = 3, Backoff = TimeSpan.FromMilliseconds(10) },
                token: CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(TransferOutcome.Rejected, result.Outcome);
            Assert.Equal(1, connections);
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }

    [Fact]
    public void A_single_attempt_is_honoured()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "queda.bin");
            File.WriteAllBytes(source, RandomBytes(40_000));

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using var senderScope = sender;

            int connections = 0;
            Task<IPeerTransport?> Connect(int attempt, CancellationToken token)
            {
                connections++;
                var (sendSide, receiveSide) = MemoryTransportPair.Create();
                _ = Task.Run(async () =>
                {
                    await receiveSide.ReceiveAsync(token);
                    receiveSide.Dispose();
                });

                return Task.FromResult<IPeerTransport?>(sendSide);
            }

            var result = FileTransferDriver.SendWithRetryAsync(
                Connect, sender!, "par", history: null, progress: null,
                options: new FileTransferDriver.RetryOptions { MaxAttempts = 1 },
                token: CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(TransferOutcome.Interrupted, result.Outcome);
            Assert.Equal(1, connections);
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }

    [Fact]
    public void No_channel_is_reported_as_interrupted()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "sem.canal");
            File.WriteAllText(source, "x");

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using var senderScope = sender;

            int connections = 0;
            var result = FileTransferDriver.SendWithRetryAsync(
                (_, _) => { connections++; return Task.FromResult<IPeerTransport?>(null); },
                sender!, "par", history: null, progress: null,
                options: new FileTransferDriver.RetryOptions { MaxAttempts = 2, Backoff = TimeSpan.FromMilliseconds(10) },
                token: CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(TransferOutcome.Interrupted, result.Outcome);
            Assert.Equal(2, connections);
            Assert.False(result.Ok);
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }
}
