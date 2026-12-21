namespace SysGuard.Tests;

using System.Diagnostics;
using SysGuard.Connect;

public sealed class BulkChannelTests
{
    [Fact]
    public void The_accept_carries_the_bulk_flag()
    {
        Assert.True(FileTransferProtocol.TryParseAccept(
            FileTransferProtocol.BuildAccept("t1", 1024, bulk: true), out _, out long offset, out bool bulk, out var error), error);
        Assert.Equal(1024, offset);
        Assert.True(bulk);

        Assert.True(FileTransferProtocol.TryParseAccept(FileTransferProtocol.BuildAccept("t1"), out _, out _, out bool noBulk, out _));
        Assert.False(noBulk);

        Assert.False(FileTransferProtocol.TryParseAccept(
            "{\"transferId\":\"t1\",\"bulk\":\"sim\"}", out _, out _, out _, out var badError));
        Assert.NotNull(badError);
    }

    [Fact]
    public async Task A_transfer_uses_the_raw_channel_when_both_sides_support_it()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            const int size = 5 * 1024 * 1024;
            var content = new byte[size];
            Random.Shared.NextBytes(content);

            string source = Path.Combine(sourceDirectory, "cru.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);
                await TestWait.WhenAll(TimeSpan.FromSeconds(60), null, send, receive);
                stopwatch.Stop();

                var received = await receive;
                Assert.True(received.Ok, received.Error);
                Assert.Equal(content, File.ReadAllBytes(received.LocalPath!));

                // O canal cru foi realmente usado: nada de base64/JSON por bloco.
                int blocks = ((MemoryTransportPair)senderSide).BulkBlocksSent;
                Assert.True(blocks > 0, "o envio não usou o canal de blocos");
                Assert.True(blocks >= size / (64 * 1024), "poucos blocos para 5 MB: " + blocks);

                Console.WriteLine($"bulk: 5 MB em {stopwatch.Elapsed.TotalSeconds:0.00}s com {blocks} blocos");
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Theory]
    [InlineData((byte)1, -5)]
    [InlineData((byte)1, 0)]
    [InlineData((byte)1, BulkFrames.MaxBlockBytes + 1)]
    [InlineData((byte)9, 10)]
    [InlineData((byte)2, 3)]
    public void A_bad_header_is_refused(byte kind, int length)
    {
        var header = new byte[BulkFrames.HeaderBytes];
        header[0] = kind;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), length);

        Assert.False(BulkFrames.TryParseHeader(header, out _, out _));
    }

    [Fact]
    public void Good_headers_are_accepted()
    {
        var data = new byte[BulkFrames.HeaderBytes];
        data[0] = BulkFrames.KindData;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), 4096);
        Assert.True(BulkFrames.TryParseHeader(data, out byte kind, out int length));
        Assert.Equal(BulkFrames.KindData, kind);
        Assert.Equal(4096, length);

        var end = new byte[BulkFrames.HeaderBytes];
        end[0] = BulkFrames.KindEnd;
        Assert.True(BulkFrames.TryParseHeader(end, out byte endKind, out int endLength));
        Assert.Equal(BulkFrames.KindEnd, endKind);
        Assert.Equal(0, endLength);
    }
}