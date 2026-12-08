namespace SysGuard.Tests;

using System.Text;
using SysGuard.Connect;

/// <summary>
/// Fuzz determinístico dos parsers do protocolo: nenhum deles pode lançar com dado corrompido, truncado
/// ou hostil — no máximo devolver false com erro. Qualquer exceção que escape aqui derruba a sessão na
/// vida real, e é justamente o que um par mal-intencionado manda.
/// </summary>
public sealed class ProtocolFuzzTests
{
    private const int Seed = 20261201;

    [Fact]
    public void Clipboard_parsers_never_throw()
    {
        foreach (var payload in Corpus())
        {
            ClipboardProtocol.TryParseInline(payload, out _, out _);
            ClipboardProtocol.TryParseInlineImage(payload, out _, out _, out _, out _);
            ClipboardProtocol.TryParseInlineRich(payload, out _, out _, out _, out _, out _);
            ClipboardProtocol.TryParseOffer(payload, out _, out _);
            ClipboardProtocol.TryParseAck(payload, out _, out _, out _);
            ClipboardProtocol.TryParseId(payload, out _, out _);
        }
    }

    [Fact]
    public void File_parsers_never_throw()
    {
        foreach (var payload in Corpus())
        {
            FileTransferProtocol.TryParseOffer(payload, out _, out _);
            FileTransferProtocol.TryParseAccept(payload, out _, out _, out _);
            FileTransferProtocol.TryParseAccept(payload, out _, out _, out _, out _);
            FileTransferProtocol.TryParseDecision(payload, out _, out _, out _);
            FileTransferProtocol.TryParseChunk(payload, out _, out _);
            FileTransferProtocol.TryParseChunkHeader(payload, out _, out _);
            FileTransferProtocol.TryParseFileEnd(payload, out _, out _);
        }
    }

    [Fact]
    public void Input_parsers_never_throw()
    {
        foreach (var payload in Corpus())
        {
            InputProtocol.TryParseMoveBatch(payload, out _, out _);
            InputProtocol.TryParseButton(payload, out _, out _);
            InputProtocol.TryParseKey(payload, out _, out _);
            InputProtocol.TryParseWheel(payload, out _, out _);
            InputProtocol.TryParseEnter(payload, out _, out _, out _, out _);
            InputProtocol.TryParseEnterAck(payload, out _, out _, out _);
            InputProtocol.TryParseLeave(payload, out _, out _, out _);
        }
    }

    [Fact]
    public void Frame_parsing_never_throws()
    {
        ConnectFrameCodec.Parse([]);

        foreach (var text in Corpus().Where(item => item is not null))
        {
            try
            {
                ConnectFrameCodec.Parse(Encoding.UTF8.GetBytes(text!));
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                Assert.Fail("Frame parsing lançou com payload hostil: " + ex.GetType().Name + " — " + ex.Message);
            }
        }
    }

    [Fact]
    public void Garbage_is_rejected_rather_than_accepted()
    {
        string[] obviouslyBad = ["", " ", "{", "}", "nada", "[]", "null", "{\"a\":}", "{\"id\":}", "{id:1}"];

        foreach (var payload in obviouslyBad)
        {
            Assert.False(ClipboardProtocol.TryParseInline(payload, out _, out _));
            Assert.False(FileTransferProtocol.TryParseOffer(payload, out _, out _));
            Assert.False(InputProtocol.TryParseMoveBatch(payload, out _, out _));
        }
    }

    /// <summary>
    /// Corpus determinístico: lixo aleatório, JSON com tipos trocados, números enormes, truncamentos e
    /// mutações byte a byte dos payloads válidos.
    /// </summary>
    private static IEnumerable<string?> Corpus()
    {
        var random = new Random(Seed);

        yield return null;
        yield return string.Empty;

        // Lixo textual.
        for (int index = 0; index < 120; index++)
        {
            int length = random.Next(1, 200);
            var builder = new StringBuilder(length);
            for (int character = 0; character < length; character++)
            {
                builder.Append((char)random.Next(0, 0x2FFF));
            }

            yield return builder.ToString();
        }

        // JSON hostil.
        string[] hostile =
        [
            "{}", "[]", "null", "true", "123", "{\"id\":1}", "{\"id\":{}}", "{\"id\":[]}",
            "{\"id\":\"a\",\"format\":1}", "{\"id\":\"a\",\"bytes\":-1}", "{\"id\":\"a\",\"bytes\":999999999999999999999}",
            "{\"id\":\"a\",\"offset\":1.5}", "{\"id\":\"a\",\"epoch\":-5}", "{\"id\":\"a\",\"x\":2,\"y\":-3}",
            "{\"id\":\"a\",\"sha256\":\"" + new string('z', 64) + "\"}", "{\"id\":\"a\",\"text\":null}",
            "{\"id\":\"a\",\"points\":[]}", "{\"id\":\"a\",\"points\":[{\"x\":0},null]}",
            "{\"id\":\"a\",\"down\":\"sim\"}", "{\"id\":\"a\",\"scanCode\":1e9}",
            "{\"id\":\"a\",\"bulk\":1}", "{\"id\":\"" + new string('a', 100_000) + "\"}",
        ];
        foreach (var payload in hostile) yield return payload;

        // Mutações dos payloads válidos.
        string[] valid =
        [
            ClipboardProtocol.BuildInline(new ClipboardText("abc", "texto", ClipboardProtocol.HashText("texto"))),
            ClipboardProtocol.BuildRich("abc", "html", "<b>x</b>"),
            ClipboardProtocol.BuildAck("abc", true),
            FileTransferProtocol.BuildAccept("abc", 1024, bulk: true),
            FileTransferProtocol.BuildChunk("abc", 0, 0, [1, 2, 3, 4]),
            InputProtocol.BuildMoveBatch(1, 2, [new MovePoint(0.5, 0.5)]),
            InputProtocol.BuildKey(0x1E, down: true, extended: false),
            InputProtocol.BuildEnter(1, 0.5, 0.5),
        ];

        foreach (var payload in valid)
        {
            // Truncamentos.
            for (int length = 0; length < payload.Length; length += Math.Max(1, payload.Length / 12))
            {
                yield return payload[..length];
            }

            // Mutação de um byte por posição amostrada.
            for (int position = 0; position < payload.Length; position += Math.Max(1, payload.Length / 20))
            {
                var bytes = Encoding.UTF8.GetBytes(payload);
                bytes[position] = (byte)random.Next(0, 256);
                yield return Encoding.UTF8.GetString(bytes);
            }
        }
    }
}
