using System.Text;

namespace SysGuard;

/// <summary>Como a leitura de uma linha terminou.</summary>
internal enum BoundedLineStatus
{
    /// <summary>Linha completa (pode ter vindo sem newline junto com o fim do stream).</summary>
    Line,

    /// <summary>O cliente fechou sem enviar nada.</summary>
    EndOfStream,

    /// <summary>Passou do teto antes do newline: a conexão precisa ser recusada.</summary>
    TooLong,
}

/// <summary>
/// Lê uma linha com teto de bytes. O pipe de controle usava <c>StreamReader.ReadLineAsync</c> sem
/// limite: qualquer processo da sessão (SID INTERACTIVE tem FullControl no pipe) podia enviar bytes sem
/// newline e fazer o processo SYSTEM crescer memória até estourar. Aqui o excesso é detectado antes de
/// continuar alocando, e quem chama responde <c>ERR TOO LONG</c> e fecha a conexão.
/// </summary>
internal static class BoundedLineReader
{
    /// <summary>Uma requisição é um comando de texto curto; 4 KiB cobre senha em base64 com folga.</summary>
    public const int DefaultMaxBytes = 4096;

    private const int ChunkBytes = 256;
    private const int InitialBufferBytes = 512;

    public static async Task<(BoundedLineStatus Status, string Line)> ReadLineAsync(
        Stream stream,
        int maxBytes,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        var chunk = new byte[ChunkBytes];
        var buffer = new byte[Math.Min(maxBytes, InitialBufferBytes)];
        int length = 0;

        while (true)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), token).ConfigureAwait(false);
            if (read == 0)
            {
                return length == 0
                    ? (BoundedLineStatus.EndOfStream, string.Empty)
                    : (BoundedLineStatus.Line, Decode(buffer, length));
            }

            int newline = Array.IndexOf(chunk, (byte)'\n', 0, read);
            int take = newline >= 0 ? newline : read;

            if (length + take > maxBytes) return (BoundedLineStatus.TooLong, string.Empty);

            if (length + take > buffer.Length)
            {
                int size = Math.Min(maxBytes, Math.Max(buffer.Length * 2, length + take));
                Array.Resize(ref buffer, size);
            }

            Buffer.BlockCopy(chunk, 0, buffer, length, take);
            length += take;

            if (newline >= 0) return (BoundedLineStatus.Line, Decode(buffer, length));
        }
    }

    private static string Decode(byte[] buffer, int length) =>
        Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r');
}
