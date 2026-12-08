namespace SysGuard.Connect;

/// <summary>
/// Canal de blocos crus sobre o mesmo stream autenticado: cada bloco vai como
/// <c>[tipo:1][tamanho:4][bytes]</c>, sem base64 e sem JSON. É usado para arquivos quando os dois lados
/// declaram suporte no aceite; quem não suporta continua no caminho de mensagens.
/// </summary>
internal interface IBulkTransport
{
    /// <summary>Um bloco de dados (até <see cref="MaxBlockBytes"/>).</summary>
    ValueTask WriteBulkAsync(ReadOnlyMemory<byte> data, CancellationToken token);

    /// <summary>Marca o fim dos dados; o que vem depois volta a ser mensagem normal.</summary>
    ValueTask WriteBulkEndAsync(CancellationToken token);

    /// <summary>Lê um bloco; <c>null</c> quando o emissor marcou o fim.</summary>
    ValueTask<byte[]?> ReadBulkAsync(CancellationToken token);
}

/// <summary>Limites do canal de blocos.</summary>
internal static class BulkFrames
{
    public const byte KindData = 1;
    public const byte KindEnd = 2;

    /// <summary>Tamanho do cabeçalho (tipo + tamanho).</summary>
    public const int HeaderBytes = 5;

    /// <summary>Teto de um bloco — maior que o bloco de mensagem, mas longe de estourar memória.</summary>
    public const int MaxBlockBytes = 1024 * 1024;

    /// <summary>Valida o cabeçalho antes de alocar qualquer memória.</summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> header, out byte kind, out int length)
    {
        kind = header[0];
        length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header[1..]);

        if (kind == KindEnd) return length == 0;
        return kind == KindData && length is > 0 and <= MaxBlockBytes;
    }
}
