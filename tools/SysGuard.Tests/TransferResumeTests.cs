namespace SysGuard.Tests;

using System.Security.Cryptography;
using System.Text;
using SysGuard.Connect;

public sealed class PartialTransferStoreTests
{
    private static string Hex(char value = 'a') => new(value, 64);

    [Fact]
    public void Key_is_stable_and_changes_with_the_manifest()
    {
        string first = PartialTransferStore.ComputeKey("peer", "a.bin", 100, Hex());
        string same = PartialTransferStore.ComputeKey("peer", "a.bin", 100, Hex());
        string otherHash = PartialTransferStore.ComputeKey("peer", "a.bin", 100, Hex('b'));
        string otherPeer = PartialTransferStore.ComputeKey("peer2", "a.bin", 100, Hex());

        Assert.Equal(first, same);
        Assert.NotEqual(first, otherHash);
        Assert.NotEqual(first, otherPeer);
        Assert.Equal(32, first.Length);
    }

    [Fact]
    public void Create_find_save_and_delete()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PartialTransferStore(directory);
            Assert.True(store.TryCreate("abc", out var partial, out var error), error);
            Assert.NotNull(partial);

            Assert.NotNull(store.Find("abc"));
            Assert.Equal(0, store.Find("abc")!.VerifiedBytes);

            // Um parcial real tem os bytes no .part: o sidecar só diz quantos são.
            File.WriteAllBytes(partial!.PartPath, new byte[4096]);
            Assert.True(partial.Save(4096, out var saveError), saveError);
            Assert.Equal(4096, store.Find("abc")!.VerifiedBytes);

            partial.Delete();
            Assert.Null(store.Find("abc"));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void A_partial_whose_bytes_do_not_match_is_ignored()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PartialTransferStore(directory);
            Assert.True(store.TryCreate("abc", out var partial, out _));
            partial!.Save(4096, out _);

            // Sidecar diz 4096, mas o .part está vazio (corrida/corrupção).
            File.WriteAllBytes(partial.PartPath, []);

            Assert.Null(store.Find("abc"));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Expired_partials_are_cleaned()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PartialTransferStore(directory, ttl: TimeSpan.FromMilliseconds(1));
            Assert.True(store.TryCreate("abc", out var partial, out _));

            Thread.Sleep(20);
            Assert.Equal(1, store.CleanupExpired());
            Assert.Null(store.Find("abc"));
            Assert.False(File.Exists(partial!.PartPath));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class TransferResumeTests
{
    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    private static string HashOf(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public async Task An_interrupted_transfer_resumes_from_the_verified_offset()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = RandomBytes(80_000);
            string source = Path.Combine(sourceDirectory, "grande.bin");
            File.WriteAllBytes(source, content);

            var store = new PartialTransferStore(StagingFile.StagingDirectory(targetDirectory));
            var offer = new TransferOffer("aaaa1111", "grande.bin", content.Length, HashOf(content));

            // 1ª tentativa: o "emissor" manda a oferta, aceita e dois blocos, e cai.
            var (firstSender, firstReceiver) = MemoryTransportPair.Create();
            var firstReceive = FileTransferDriver.ReceiveAsync(firstReceiver, targetDirectory, "par", _ => true, partials: store);

            await firstSender.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None);
            await firstSender.ReceiveAsync(CancellationToken.None);

            // O receptor anuncia o canal cru: os blocos vão sem JSON.
            int chunkBytes = FileSender.DefaultChunkBytes;
            var bulkSender = (IBulkTransport)firstSender;
            await bulkSender.WriteBulkAsync(content[..chunkBytes], CancellationToken.None);
            await bulkSender.WriteBulkAsync(content[chunkBytes..(chunkBytes * 2)], CancellationToken.None);
            firstSender.Dispose();

            Assert.True(await TestWait.Completes(firstReceive, TimeSpan.FromSeconds(10)), "a primeira tentativa não terminou");
            var firstResult = await firstReceive;
            Assert.Equal(TransferOutcome.Interrupted, firstResult.Outcome);
            Assert.Equal(chunkBytes * 2, firstResult.Bytes);

            string key = PartialTransferStore.ComputeKey("par", offer.FileName, offer.Size, offer.Sha256);
            var partial = store.Find(key);
            Assert.NotNull(partial);
            Assert.Equal(chunkBytes * 2, partial!.VerifiedBytes);

            // 2ª tentativa: emissor real, mesmo arquivo (novo id, mesmo manifesto).
            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (secondSender, secondReceiver) = MemoryTransportPair.Create();
                var send = FileTransferDriver.SendAsync(secondSender, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(secondReceiver, targetDirectory, "par", _ => true, partials: store);

                await TestWait.WhenAll(TimeSpan.FromSeconds(30), null, send, receive);

                var received = await receive;
                Assert.True(received.Ok, received.Error);
                Assert.Equal(content, File.ReadAllBytes(received.LocalPath!));
                Assert.Null(store.Find(key));
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void A_changed_source_does_not_reuse_the_partial()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PartialTransferStore(directory);
            Assert.True(store.TryCreate("abc", out var partial, out _));
            File.WriteAllBytes(partial!.PartPath, new byte[1024]);
            partial.Save(1024, out _);

            string otherKey = PartialTransferStore.ComputeKey("par", "grande.bin", 80_000, HashOf(RandomBytes(10)));

            Assert.NotNull(store.Find("abc"));
            Assert.Null(store.Find(otherKey));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public async Task A_hash_failure_deletes_the_partial()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var content = Encoding.UTF8.GetBytes("conteúdo");
            var store = new PartialTransferStore(StagingFile.StagingDirectory(directory));
            string key = PartialTransferStore.ComputeKey("par", "errado.bin", content.Length, new string('f', 64));

            Assert.True(store.TryCreate(key, out _, out _));

            var (senderSide, receiverSide) = MemoryTransportPair.Create();
            var receive = FileTransferDriver.ReceiveAsync(receiverSide, directory, "par", _ => true, partials: store);

            var offer = new TransferOffer("bbbb2222", "errado.bin", content.Length, new string('f', 64));
            await senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None);
            await senderSide.ReceiveAsync(CancellationToken.None);
            var bulkSender2 = (IBulkTransport)senderSide;
            await bulkSender2.WriteBulkAsync(content, CancellationToken.None);
            await bulkSender2.WriteBulkEndAsync(CancellationToken.None);
            await senderSide.SendAsync(ConnectKinds.FileEnd, FileTransferProtocol.BuildFileEnd(offer.TransferId, content.Length, new string('f', 64)), CancellationToken.None);

            Assert.True(await TestWait.Completes(receive, TimeSpan.FromSeconds(10)));
            Assert.Equal(TransferOutcome.Failed, (await receive).Outcome);
            Assert.Null(store.Find(key));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
