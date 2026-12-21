namespace SysGuard.Tests;

using System.Diagnostics;
using System.Security.Cryptography;
using SysGuard.Connect;

public sealed class TransferVolumeTests
{
    [Fact]
    public async Task A_20_megabyte_file_round_trips()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            const int size = 20 * 1024 * 1024;
            var content = new byte[size];
            Random.Shared.NextBytes(content);

            string source = Path.Combine(sourceDirectory, "volume.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromMinutes(5), "a transferência não terminou", send, receive);
                stopwatch.Stop();

                var sent = await send;
                var received = await receive;
                Assert.True(sent.Ok, sent.Error);
                Assert.True(received.Ok, received.Error);

                string published = received.LocalPath!;
                Assert.True(File.Exists(published));
                Assert.Equal(size, new FileInfo(published).Length);

                string expected = Convert.ToHexString(SHA256.HashData(content));
                string actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(published)));
                Assert.Equal(expected, actual);

                Console.WriteLine($"volume: 20 MB em {stopwatch.Elapsed.TotalSeconds:0.0}s");
            }

            // Staging fica limpo depois do commit.
            string staging = StagingFile.StagingDirectory(targetDirectory);
            string[] leftovers = Directory.Exists(staging) ? Directory.GetFiles(staging) : [];
            Assert.True(leftovers.Length == 0, "sobrou arquivo em staging: " + string.Join(", ", leftovers));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public async Task Many_small_transfers_leave_no_staging_and_no_errors()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            const int count = 50;
            for (int index = 0; index < count; index++)
            {
                string source = Path.Combine(sourceDirectory, $"nota-{index:D2}.txt");
                File.WriteAllText(source, new string((char)('a' + (index % 26)), 200 + index));

                Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
                using (sender)
                {
                    var (senderSide, receiverSide) = MemoryTransportPair.Create();
                    var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                    var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                    await TestWait.WhenAll(TimeSpan.FromSeconds(30), $"transferência {index} não terminou", send, receive);
                    var sent = await send;
                    var received = await receive;
                    Assert.True(sent.Ok, "envio " + index + ": " + sent.Error);
                    Assert.True(received.Ok, "recebimento " + index + ": " + received.Error);
                }
            }

            Assert.Equal(count, Directory.EnumerateFiles(targetDirectory).Count());

            string staging = StagingFile.StagingDirectory(targetDirectory);
            string[] leftovers = Directory.Exists(staging) ? Directory.GetFiles(staging) : [];
            Assert.True(leftovers.Length == 0, "sobrou arquivo em staging: " + string.Join(", ", leftovers));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public async Task A_file_with_a_duplicate_name_gets_a_suffix_without_overwriting()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            File.WriteAllText(Path.Combine(sourceDirectory, "mesmo.txt"), "primeiro");
            File.WriteAllText(Path.Combine(targetDirectory, "mesmo.txt"), "que já estava aqui");

            Assert.True(FileSender.TryCreate(Path.Combine(sourceDirectory, "mesmo.txt"), out var first, out _));
            using (first)
            {
                var (a1, b1) = MemoryTransportPair.Create();
                var send1 = FileTransferDriver.SendAsync(a1, first!, "par");
                var receive1 = FileTransferDriver.ReceiveAsync(b1, targetDirectory, "par", accept: _ => true);
                await TestWait.WhenAll(TimeSpan.FromSeconds(30), null, send1, receive1);
                var received1 = await receive1;
                Assert.True(received1.Ok, received1.Error);
                Assert.EndsWith("mesmo (1).txt", received1.LocalPath);
            }

            Assert.Equal("que já estava aqui", File.ReadAllText(Path.Combine(targetDirectory, "mesmo.txt")));
            Assert.Equal("primeiro", File.ReadAllText(Path.Combine(targetDirectory, "mesmo (1).txt")));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
    [Fact]
    public async Task A_100_megabyte_file_round_trips()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            const int size = 100 * 1024 * 1024;
            var content = new byte[size];
            Random.Shared.NextBytes(content);

            string source = Path.Combine(sourceDirectory, "grande.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromMinutes(5), "a transferência de 100 MB não terminou", send, receive);
                stopwatch.Stop();

                var sent = await send;
                var received = await receive;
                Assert.True(sent.Ok, sent.Error);
                Assert.True(received.Ok, received.Error);

                string published = received.LocalPath!;
                Assert.Equal(size, new FileInfo(published).Length);

                using var sourceStream = File.OpenRead(source);
                using var targetStream = File.OpenRead(published);
                byte[] expectedHash = SHA256.HashData(sourceStream);
                byte[] actualHash = SHA256.HashData(targetStream);
                Assert.Equal(Convert.ToHexString(expectedHash), Convert.ToHexString(actualHash));

                Console.WriteLine($"volume: 100 MB em {stopwatch.Elapsed.TotalSeconds:0.0}s");
            }

            string staging = StagingFile.StagingDirectory(targetDirectory);
            string[] leftovers = Directory.Exists(staging) ? Directory.GetFiles(staging) : [];
            Assert.True(leftovers.Length == 0, "sobrou arquivo em staging: " + string.Join(", ", leftovers));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
    /// <summary>
    /// 512 MB gerado e conferido **em streaming**: o teste não segura o arquivo inteiro em memória, então
    /// prova que o caminho de produção aguenta volume grande sem inflar o processo.
    /// </summary>
    [Fact]
    public async Task A_512_megabyte_file_streams_through()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "meio-giga.bin");
            const int total = 512 * 1024 * 1024;
            const int block = 1024 * 1024;

            var random = new Random(20261201);
            using (var stream = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[block];
                for (long written = 0; written < total; written += block)
                {
                    random.NextBytes(buffer);
                    stream.Write(buffer, 0, block);
                }
            }

            Assert.Equal(total, new FileInfo(source).Length);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromMinutes(10), "a transferência de 512 MB não terminou", send, receive);
                stopwatch.Stop();

                var sent = await send;
                var received = await receive;
                Assert.True(sent.Ok, sent.Error);
                Assert.True(received.Ok, received.Error);

                string published = received.LocalPath!;
                Assert.Equal(total, new FileInfo(published).Length);

                using var sourceStream = File.OpenRead(source);
                using var targetStream = File.OpenRead(published);
                Assert.Equal(
                    Convert.ToHexString(SHA256.HashData(sourceStream)),
                    Convert.ToHexString(SHA256.HashData(targetStream)));

                Console.WriteLine($"volume: 512 MB em {stopwatch.Elapsed.TotalSeconds:0.0}s");
            }

            string staging = StagingFile.StagingDirectory(targetDirectory);
            string[] leftovers = Directory.Exists(staging) ? Directory.GetFiles(staging) : [];
            Assert.True(leftovers.Length == 0, "sobrou arquivo em staging: " + string.Join(", ", leftovers));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
    /// <summary>
    /// 1 GB — o item do gate da Fase 4. Fica atrás de `SYSGUARD_VOLUME_1GB=1` para não pesar na suíte do
    /// dia a dia; roda em streaming, então a memória não acompanha o tamanho do arquivo.
    /// </summary>
    [Fact]
    public async Task A_1_gigabyte_file_streams_through_when_asked()
    {
        if (Environment.GetEnvironmentVariable("SYSGUARD_VOLUME_1GB") != "1")
        {
            Console.WriteLine("SKIP volume 1 GB: defina SYSGUARD_VOLUME_1GB=1 para rodar.");
            return;
        }

        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "um-giga.bin");
            const int total = 1024 * 1024 * 1024;
            const int block = 1024 * 1024;

            var random = new Random(20261202);
            using (var stream = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[block];
                for (long written = 0; written < total; written += block)
                {
                    random.NextBytes(buffer);
                    stream.Write(buffer, 0, block);
                }
            }

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create(bulkCapacity: 8);
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromMinutes(20), "a transferência de 1 GB não terminou", send, receive);
                stopwatch.Stop();

                var sent = await send;
                var received = await receive;
                Assert.True(sent.Ok, sent.Error);
                Assert.True(received.Ok, received.Error);

                string published = received.LocalPath!;
                Assert.Equal(total, new FileInfo(published).Length);

                using var sourceStream = File.OpenRead(source);
                using var targetStream = File.OpenRead(published);
                Assert.Equal(
                    Convert.ToHexString(SHA256.HashData(sourceStream)),
                    Convert.ToHexString(SHA256.HashData(targetStream)));

                Console.WriteLine($"volume: 1 GB em {stopwatch.Elapsed.TotalSeconds:0.0}s");
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
    /// <summary>
    /// 5 GB — o teto do gate da Fase 4. Atrás de `SYSGUARD_VOLUME_5GB=1` porque gasta ~10 GB de disco e
    /// alguns minutos; roda em streaming, então a memória não acompanha o tamanho.
    /// </summary>
    [Fact]
    public async Task A_5_gigabyte_file_streams_through_when_asked()
    {
        if (Environment.GetEnvironmentVariable("SYSGUARD_VOLUME_5GB") != "1")
        {
            Console.WriteLine("SKIP volume 5 GB: defina SYSGUARD_VOLUME_5GB=1 para rodar.");
            return;
        }

        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "cinco-gigas.bin");
            const long total = 5L * 1024 * 1024 * 1024;
            const int block = 4 * 1024 * 1024;

            var random = new Random(20261205);
            using (var stream = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[block];
                for (long written = 0; written < total; written += block)
                {
                    random.NextBytes(buffer);
                    stream.Write(buffer, 0, block);
                }
            }

            Assert.Equal(total, new FileInfo(source).Length);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create(bulkCapacity: 8);
                var stopwatch = Stopwatch.StartNew();

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromMinutes(30), "a transferência de 5 GB não terminou", send, receive);
                stopwatch.Stop();

                var sent = await send;
                var received = await receive;
                Assert.True(sent.Ok, sent.Error);
                Assert.True(received.Ok, received.Error);

                string published = received.LocalPath!;
                Assert.Equal(total, new FileInfo(published).Length);

                using var sourceStream = File.OpenRead(source);
                using var targetStream = File.OpenRead(published);
                Assert.Equal(
                    Convert.ToHexString(SHA256.HashData(sourceStream)),
                    Convert.ToHexString(SHA256.HashData(targetStream)));

                Console.WriteLine($"volume: 5 GB em {stopwatch.Elapsed.TotalSeconds:0.0}s");
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
}