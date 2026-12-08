namespace SysGuard.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using SysGuard.Connect;

public sealed class FileSenderTests
{
    [Fact]
    public void Reads_the_whole_file_in_order()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string path = Path.Combine(directory, "entrada.bin");
            var content = new byte[100_000];
            Random.Shared.NextBytes(content);
            File.WriteAllBytes(path, content);

            Assert.True(FileSender.TryCreate(path, out var sender, out var error), error);
            using (sender)
            {
                Assert.Equal(content.Length, sender!.Size);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), sender.Sha256);

                var rebuilt = new List<byte>(content.Length);
                int chunks = 0;
                while (true)
                {
                    Assert.True(sender.TryReadNext(out var data, out var readError), readError);
                    if (data is null) break;
                    rebuilt.AddRange(data);
                    chunks++;
                }

                Assert.True(chunks > 1);
                Assert.Equal(content, rebuilt.ToArray());
                Assert.Equal(content.Length, sender.Offset);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Empty_and_missing_files_are_refused()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string empty = Path.Combine(directory, "vazio.bin");
            File.WriteAllBytes(empty, []);

            Assert.False(FileSender.TryCreate(empty, out var sender, out var error));
            Assert.Null(sender);
            Assert.NotNull(error);

            Assert.False(FileSender.TryCreate(Path.Combine(directory, "nao-existe.bin"), out _, out _));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Changing_the_source_is_detected()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string path = Path.Combine(directory, "muda.bin");
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes("conteudo original"));

            Assert.True(FileSender.TryCreate(path, out var sender, out _));
            using (sender)
            {
                Assert.True(sender!.IsSourceUnchanged(out _));

                File.WriteAllBytes(path, Encoding.UTF8.GetBytes("conteudo alterado"));
                Assert.False(sender.IsSourceUnchanged(out var error));
                Assert.NotNull(error);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class FileTransferDriverTests
{
    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    private static string HashOf(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public void Transfer_completes_on_both_sides_and_records_history()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        var historyDirectory = TestPaths.NewDirectory();
        try
        {
            var content = RandomBytes(40_000);
            string source = Path.Combine(sourceDirectory, "relatório final.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransport.CreatePair();
                var history = new TransferHistoryStore(historyDirectory);

                var sendTask = FileTransferDriver.SendAsync(senderSide, sender!, "par", history);
                var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true, history);

                Task.WaitAll([sendTask, receiveTask], TimeSpan.FromSeconds(30));

                Assert.True(sendTask.Result.Ok, sendTask.Result.Error);
                Assert.True(receiveTask.Result.Ok, receiveTask.Result.Error);
                Assert.Equal(content.Length, receiveTask.Result.Bytes);

                Assert.NotNull(receiveTask.Result.LocalPath);
                Assert.Equal(content, File.ReadAllBytes(receiveTask.Result.LocalPath!));
                Assert.Equal("relatório final.bin", Path.GetFileName(receiveTask.Result.LocalPath));

                var records = history.ReadRecent();
                Assert.Equal(2, records.Count);
                Assert.Contains(records, record => record.Direction == TransferRecord.DirectionIncoming && record.State == "completed");
                Assert.Contains(records, record => record.Direction == TransferRecord.DirectionOutgoing && record.State == "completed");
                Assert.All(records, record => Assert.Equal(content.Length, record.VerifiedBytes));
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
            TestPaths.TryDelete(historyDirectory);
        }
    }

    [Fact]
    public void Rejected_offer_creates_no_file()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "recusado.bin");
            File.WriteAllBytes(source, RandomBytes(2048));

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransport.CreatePair();

                var sendTask = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => false);

                Task.WaitAll([sendTask, receiveTask], TimeSpan.FromSeconds(20));

                Assert.Equal(TransferOutcome.Rejected, sendTask.Result.Outcome);
                Assert.Equal(TransferOutcome.Rejected, receiveTask.Result.Outcome);
                Assert.Empty(Directory.GetFiles(targetDirectory, "*", SearchOption.AllDirectories));
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void Wrong_hash_is_refused_and_nothing_is_published()
    {
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = Encoding.UTF8.GetBytes("conteúdo que não bate com o hash");
            string wrongHash = new('f', 64);
            var (senderSide, receiverSide) = MemoryTransport.CreatePair();

            var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

            var offer = new TransferOffer("aaaa1111", "mentira.bin", content.Length, wrongHash);
            senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            var (status, frame, _) = senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(ConnectKinds.TransferAccept, frame!.Kind);

            senderSide.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk(offer.TransferId, 0, 0, content), CancellationToken.None).GetAwaiter().GetResult();
            senderSide.SendAsync(ConnectKinds.FileEnd, FileTransferProtocol.BuildFileEnd(offer.TransferId, content.Length, wrongHash), CancellationToken.None).GetAwaiter().GetResult();

            var (finalStatus, finalFrame, _) = senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            Assert.True(receiveTask.Wait(TimeSpan.FromSeconds(20)));
            Assert.Equal(TransferOutcome.Failed, receiveTask.Result.Outcome);
            Assert.Contains("hash", receiveTask.Result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ConnectKinds.FileCancel, finalFrame!.Kind);
            Assert.False(File.Exists(Path.Combine(targetDirectory, "mentira.bin")));
            Assert.False(Directory.Exists(StagingFile.StagingDirectory(targetDirectory)));
            _ = status;
            _ = finalStatus;
        }
        finally
        {
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void Chunk_out_of_order_is_refused()
    {
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = Encoding.UTF8.GetBytes("0123456789");
            var (senderSide, receiverSide) = MemoryTransport.CreatePair();
            var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

            var offer = new TransferOffer("bbbb2222", "ordem.bin", content.Length, HashOf(content));
            senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            // Offset errado de propósito.
            senderSide.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk(offer.TransferId, 0, 5, content), CancellationToken.None).GetAwaiter().GetResult();

            Assert.True(receiveTask.Wait(TimeSpan.FromSeconds(20)));
            Assert.Equal(TransferOutcome.Failed, receiveTask.Result.Outcome);
            Assert.Contains("ordem", receiveTask.Result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(targetDirectory, "ordem.bin")));
        }
        finally
        {
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void A_dropped_carrier_leaves_no_partial_file()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "cai.bin");
            File.WriteAllBytes(source, RandomBytes(64_000));

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransport.CreatePair();
                var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(sender!.Offer), CancellationToken.None).GetAwaiter().GetResult();
                senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

                senderSenderSendFirstChunk(senderSide, sender);
                senderSide.Dispose();

                Assert.True(receiveTask.Wait(TimeSpan.FromSeconds(20)));
                Assert.Equal(TransferOutcome.Interrupted, receiveTask.Result.Outcome);
                Assert.False(File.Exists(Path.Combine(targetDirectory, "cai.bin")));
                Assert.False(Directory.Exists(StagingFile.StagingDirectory(targetDirectory)));
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    private static void senderSenderSendFirstChunk(IPeerTransport transport, FileSender sender)
    {
        Assert.True(sender.TryOpen(0, out _));
        Assert.True(sender.TryReadNext(out var data, out _));
        Assert.NotNull(data);

        transport.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk(sender.TransferId, 0, 0, data!), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    [Fact]
    public void Heartbeat_pings_do_not_break_the_transfer()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "com-ping.bin");
            var content = RandomBytes(20_000);
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransport.CreatePair();

                var sendTask = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receiveTask = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                // PING no meio do caminho: os dois lados precisam responder/ignorar sem quebrar a transferência.
                receiverSide.SendAsync(ConnectKinds.Ping, null, CancellationToken.None).GetAwaiter().GetResult();
                senderSide.SendAsync(ConnectKinds.Ping, null, CancellationToken.None).GetAwaiter().GetResult();

                Task.WaitAll([sendTask, receiveTask], TimeSpan.FromSeconds(30));

                Assert.True(sendTask.Result.Ok, sendTask.Result.Error);
                Assert.True(receiveTask.Result.Ok, receiveTask.Result.Error);
                Assert.Equal(content, File.ReadAllBytes(receiveTask.Result.LocalPath!));
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Offer_already_read_can_be_handed_to_the_receiver(bool revokeBeforeCommit, bool revokeSend)
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "adiantado.txt");
            File.WriteAllText(source, "conteúdo entregue com a oferta já lida");

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransport.CreatePair();
                var offer = sender!.Offer;

                // O emissor manda a oferta e espera; o "agente" lê essa oferta do loop da sessão e
                // entrega o manifesto já interpretado para o receptor.
                bool canSend = true;
                var sendProgress = new DirectProgress(bytes =>
                {
                    if (revokeSend && bytes == offer.Size) canSend = false;
                });
                var sendTask = FileTransferDriver.SendAsync(senderSide, sender, "par", progress: sendProgress,
                    canSend: () => canSend);

                var (status, frame, _) = receiverSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(FileTransferProtocol.TryParseOffer(frame!.PayloadJson, out var parsed, out _));

                bool authorized = true;
                var progress = new DirectProgress(bytes =>
                {
                    if (revokeBeforeCommit && bytes == offer.Size) authorized = false;
                });
                var receiveTask = FileTransferDriver.ReceiveOfferedAsync(receiverSide, parsed!, targetDirectory, "par",
                    progress: progress, canReceive: () => authorized);

                Assert.True(Task.WaitAll([sendTask, receiveTask], TimeSpan.FromSeconds(30)));
                if (revokeBeforeCommit || revokeSend)
                {
                    Assert.False(receiveTask.Result.Ok);
                    Assert.Empty(Directory.EnumerateFiles(targetDirectory));
                    return;
                }
                Assert.True(receiveTask.Result.Ok, receiveTask.Result.Error);
                Assert.Equal(File.ReadAllText(source), File.ReadAllText(receiveTask.Result.LocalPath!));
                _ = status;
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    private sealed class DirectProgress(Action<long> callback) : IProgress<long>
    {
        public void Report(long value) => callback(value);
    }

    /// <summary>Par de transportes em memória ligados um ao outro (canal de frames).</summary>
    private sealed class MemoryTransport : IPeerTransport
    {
        private readonly Channel<ConnectFrame> _inbox = Channel.CreateUnbounded<ConnectFrame>();
        private MemoryTransport? _peer;

        public static (MemoryTransport Sender, MemoryTransport Receiver) CreatePair()
        {
            var first = new MemoryTransport();
            var second = new MemoryTransport();
            first._peer = second;
            second._peer = first;
            return (first, second);
        }

        public string RemoteId => "memoria";

        public Task SendAsync(string kind, string? payloadJson, CancellationToken token)
        {
            var peer = _peer ?? throw new ObjectDisposedException(nameof(MemoryTransport));
            return peer._inbox.Writer.WriteAsync(new ConnectFrame(kind, null, null, 0, payloadJson), token).AsTask();
        }

        public async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token)
        {
            try
            {
                var frame = await _inbox.Reader.ReadAsync(token).ConfigureAwait(false);
                return (ConnectFrameStatus.Frame, frame, null);
            }
            catch (ChannelClosedException)
            {
                return (ConnectFrameStatus.EndOfStream, null, "canal fechado");
            }
        }

        /// <summary>Derrubar o transporte fecha os dois sentidos: o par enxerga o fim do canal.</summary>
        public void Dispose()
        {
            _inbox.Writer.TryComplete();
            _peer?._inbox.Writer.TryComplete();
        }
    }
}
