namespace SysGuard.Tests;

using SysGuard.Connect;

/// <summary>
/// Caminhos de falha do recebimento e do envio: staging bloqueado, origem que sumiu e pasta de destino
/// inexistente. Em todos, nada pode ser publicado e nada pode ficar em staging.
/// </summary>
public sealed class TransferFailureTests
{
    [Fact]
    public async Task A_blocked_staging_directory_fails_cleanly()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            System.Text.Encoding enc = System.Text.Encoding.UTF8;
            string source = Path.Combine(sourceDirectory, "bloqueado.txt");
            File.WriteAllText(source, "conteúdo que não vai chegar");

            // Um arquivo no lugar da pasta de staging: Directory.CreateDirectory falha.
            string staging = StagingFile.StagingDirectory(targetDirectory);
            File.WriteAllText(staging, "eu sou um arquivo, não uma pasta");

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromSeconds(30), null, send, receive);
                Assert.False((await receive).Ok, "o recebimento não pode terminar bem sem staging");
                Assert.False((await send).Ok);
            }

            Assert.False(File.Exists(Path.Combine(targetDirectory, "bloqueado.txt")), "nada pode ser publicado");
            Assert.True(File.Exists(staging), "o arquivo que bloqueia continua onde estava");
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void A_source_that_disappears_before_the_offer_is_refused()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "some.txt");
            File.WriteAllText(source, new string('a', 5000));
            File.Delete(source);

            Assert.False(FileSender.TryCreate(source, out var sender, out var error));
            Assert.Null(sender);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }

    [Fact]
    public void A_directory_is_not_a_file_to_send()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            Assert.False(FileSender.TryCreate(sourceDirectory, out var sender, out var error));
            Assert.Null(sender);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }

    [Fact]
    public async Task A_file_deleted_after_the_offer_fails_cleanly_on_both_sides()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "some.txt");
            File.WriteAllText(source, new string('b', 4000));

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                // A oferta já tem nome/tamanho/hash; o arquivo some antes do primeiro bloco. O emissor
                // precisa avisar (CANCEL) para o receptor não ficar esperando blocos para sempre.
                File.Delete(source);

                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromSeconds(20), "os dois lados não terminaram", send, receive);

                Assert.False((await send).Ok, "sem o arquivo, o envio não pode concluir");
                Assert.False((await receive).Ok, "sem o arquivo, o recebimento não pode concluir");
            }

            Assert.False(File.Exists(Path.Combine(targetDirectory, "some.txt")));

            string staging = StagingFile.StagingDirectory(targetDirectory);
            string[] leftovers = Directory.Exists(staging) ? Directory.GetFiles(staging) : [];
            Assert.True(leftovers.Length == 0, "sobrou parcial: " + string.Join(", ", leftovers));
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(targetDirectory);
        }
    }
    [Fact]
    public async Task A_missing_destination_folder_is_created_or_fails_cleanly()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        var targetDirectory = Path.Combine(TestPaths.NewDirectory(), "ainda-nao-existe");
        try
        {
            string source = Path.Combine(sourceDirectory, "novo.txt");
            File.WriteAllText(source, "destino criado no recebimento");

            Assert.True(FileSender.TryCreate(source, out var sender, out _));
            using (sender)
            {
                var (senderSide, receiverSide) = MemoryTransportPair.Create();
                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

                await TestWait.WhenAll(TimeSpan.FromSeconds(30), null, send, receive);

                // Ou cria a pasta e publica, ou falha limpo — nunca "conclui" sem o arquivo.
                var received = await receive;
                if (received.Ok)
                {
                    Assert.True(File.Exists(received.LocalPath));
                }
                else
                {
                    Assert.False(File.Exists(Path.Combine(targetDirectory, "novo.txt")));
                }
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
            TestPaths.TryDelete(Path.GetDirectoryName(targetDirectory)!);
        }
    }
}
