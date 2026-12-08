namespace SysGuard.Tests;

using SysGuard.Connect;

/// <summary>
/// Transporte só de mensagens (sem canal de blocos): força o caminho JSON, que é o que estes testes
/// precisam para mandar frames "na mão" sem negociar bloco cru no aceite.
/// </summary>
internal sealed class JsonOnlyTransport : IPeerTransport
{
    private readonly IPeerTransport _inner;

    public JsonOnlyTransport(IPeerTransport inner) => _inner = inner;

    public string RemoteId => _inner.RemoteId;

    public Task SendAsync(string kind, string? payloadJson, CancellationToken token) => _inner.SendAsync(kind, payloadJson, token);

    public Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token) => _inner.ReceiveAsync(token);

    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// Abuso do protocolo de arquivo: um par hostil manda sequências que o fluxo normal nunca produz. Em
/// todas, os dois lados têm que **terminar** (nada de pendurar) e nada pode ser publicado.
/// </summary>
public sealed class FileTransferAbuseTests
{
    private static TransferOffer OfferFor(string name, byte[] content) =>
        new("cccc3333", name, content.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant());

    [Fact]
    public void A_file_end_without_any_chunk_fails_cleanly()
    {
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = new byte[100];
            var offer = OfferFor("vazio.bin", content);
            var (rawSender, rawReceiver) = MemoryTransportPair.Create();
            IPeerTransport senderSide = new JsonOnlyTransport(rawSender);
            IPeerTransport receiverSide = new JsonOnlyTransport(rawReceiver);
            var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

            senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            // Fim sem nenhum bloco.
            senderSide.SendAsync(ConnectKinds.FileEnd, FileTransferProtocol.BuildFileEnd(offer.TransferId, content.Length, offer.Sha256), CancellationToken.None).GetAwaiter().GetResult();

            Assert.True(receive.Wait(TimeSpan.FromSeconds(10)), "o receptor não terminou");
            Assert.False(receive.Result.Ok);
            Assert.False(File.Exists(Path.Combine(targetDirectory, "vazio.bin")));
        }
        finally
        {
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void A_chunk_of_another_transfer_is_refused()
    {
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = new byte[64];
            var offer = OfferFor("outro.bin", content);
            var (rawSender, rawReceiver) = MemoryTransportPair.Create();
            IPeerTransport senderSide = new JsonOnlyTransport(rawSender);
            IPeerTransport receiverSide = new JsonOnlyTransport(rawReceiver);
            var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

            senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            // Bloco com id de outra transferência, no modo de mensagens.
            senderSide.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk("dddd4444", 0, 0, content), CancellationToken.None).GetAwaiter().GetResult();

            Assert.True(receive.Wait(TimeSpan.FromSeconds(10)), "o receptor não terminou");
            Assert.False(receive.Result.Ok);
            Assert.False(File.Exists(Path.Combine(targetDirectory, "outro.bin")));
        }
        finally
        {
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void An_unknown_frame_kind_during_the_transfer_aborts()
    {
        var targetDirectory = TestPaths.NewDirectory();
        try
        {
            var content = new byte[64];
            var offer = OfferFor("estranho.bin", content);
            var (rawSender, rawReceiver) = MemoryTransportPair.Create();
            IPeerTransport senderSide = new JsonOnlyTransport(rawSender);
            IPeerTransport receiverSide = new JsonOnlyTransport(rawReceiver);
            var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", accept: _ => true);

            senderSide.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            senderSide.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();
            // PONG é ignorado de propósito (heartbeat); este é um tipo que não existe no protocolo.
            senderSide.SendAsync("NAO_EXISTE", null, CancellationToken.None).GetAwaiter().GetResult();

            Assert.True(receive.Wait(TimeSpan.FromSeconds(10)), "o receptor não terminou");
            Assert.False(receive.Result.Ok);
            Assert.Contains("inesperada", receive.Result.Error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestPaths.TryDelete(targetDirectory);
        }
    }

    [Fact]
    public void An_accept_for_another_transfer_is_refused_by_the_sender()
    {
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            string source = Path.Combine(sourceDirectory, "aceite-errado.txt");
            File.WriteAllText(source, "conteúdo");

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var (rawSender, rawReceiver) = MemoryTransportPair.Create();
            IPeerTransport senderSide = new JsonOnlyTransport(rawSender);
            IPeerTransport receiverSide = new JsonOnlyTransport(rawReceiver);

                // O par aceita uma transferência DIFERENTE.
                _ = Task.Run(async () =>
                {
                    await receiverSide.ReceiveAsync(CancellationToken.None);
                    await receiverSide.SendAsync(ConnectKinds.TransferAccept,
                        FileTransferProtocol.BuildAccept("zzzz9999", 0), CancellationToken.None);
                });

                var send = FileTransferDriver.SendAsync(senderSide, sender!, "par");
                Assert.True(send.Wait(TimeSpan.FromSeconds(10)), "o emissor não terminou");
                Assert.False(send.Result.Ok);
                Assert.Contains("outra transferência", send.Result.Error!, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            TestPaths.TryDelete(sourceDirectory);
        }
    }
}
