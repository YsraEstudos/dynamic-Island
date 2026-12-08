using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace SysGuard.Connect;

/// <summary>
/// Transcript do handshake e derivação do SAS. As duas assinaturas (servidor e cliente) cobrem os
/// mesmos bytes — versão, os dois IDs e os dois nonces — mudando só o estágio, o que impede refletir
/// uma assinatura de um lado para o outro e amarra o código de pareamento às duas identidades.
/// </summary>
internal static class HandshakeTranscript
{
    public const byte StageServer = 2;
    public const byte StageClient = 3;

    private static ReadOnlySpan<byte> HandshakeContext => "guardion-connect/handshake/v1"u8;
    private static ReadOnlySpan<byte> SasContext => "guardion-connect/sas/v1"u8;

    /// <summary>Bytes assinados por cada lado: contexto, estágio, versão, IDs e nonces.</summary>
    public static byte[] Build(
        byte stage,
        byte major,
        byte minor,
        ReadOnlySpan<byte> clientHash,
        ReadOnlySpan<byte> serverHash,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce)
    {
        if (clientHash.Length != 32 || serverHash.Length != 32) throw new ArgumentException("hash de identidade precisa ter 32 bytes");
        if (clientNonce.Length != 32 || serverNonce.Length != 32) throw new ArgumentException("nonce precisa ter 32 bytes");

        var writer = new ArrayBufferWriter<byte>(160);
        Write(writer, HandshakeContext);
        WriteByte(writer, 0);
        WriteByte(writer, stage);
        WriteByte(writer, major);
        WriteByte(writer, minor);
        Write(writer, clientHash);
        Write(writer, serverHash);
        Write(writer, clientNonce);
        Write(writer, serverNonce);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Código de 6 dígitos derivado das duas identidades e dos dois nonces, ordenado por ID para os
    /// dois lados chegarem ao mesmo número. É o que o usuário compara entre os dispositivos.
    /// </summary>
    public static string ComputeSas(
        byte major,
        byte minor,
        string clientId,
        ReadOnlySpan<byte> clientNonce,
        string serverId,
        ReadOnlySpan<byte> serverNonce)
    {
        if (clientNonce.Length != 32 || serverNonce.Length != 32) throw new ArgumentException("nonce precisa ter 32 bytes");

        var clientHash = ConnectIdentity.Hash(clientId);
        var serverHash = ConnectIdentity.Hash(serverId);
        if (clientHash.Length != 32 || serverHash.Length != 32) throw new ArgumentException("id de identidade inválido");

        bool clientFirst = string.CompareOrdinal(clientId, serverId) <= 0;
        var firstHash = clientFirst ? clientHash : serverHash;
        var secondHash = clientFirst ? serverHash : clientHash;
        var firstNonce = clientFirst ? clientNonce : serverNonce;
        var secondNonce = clientFirst ? serverNonce : clientNonce;

        var writer = new ArrayBufferWriter<byte>(160);
        Write(writer, SasContext);
        WriteByte(writer, 0);
        WriteByte(writer, major);
        WriteByte(writer, minor);
        Write(writer, firstHash);
        Write(writer, secondHash);
        Write(writer, firstNonce);
        Write(writer, secondNonce);

        var hash = SHA256.HashData(writer.WrittenSpan);
        uint value = BinaryPrimitives.ReadUInt32BigEndian(hash);
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>Formata "123456" como "123 456" (o que a janela mostra).</summary>
    public static string FormatForDisplay(string sas) =>
        sas.Length == 6 ? sas[..3] + " " + sas[3..] : sas;

    public static byte[] RandomNonce() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Comparação em tempo constante (IDs e SAS não vazam por tempo de resposta).</summary>
    public static bool FixedTimeEquals(string first, string second) =>
        CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(first),
            System.Text.Encoding.UTF8.GetBytes(second));

    private static void Write(IBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        var span = writer.GetSpan(value.Length);
        value.CopyTo(span);
        writer.Advance(value.Length);
    }

    private static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        var span = writer.GetSpan(1);
        span[0] = value;
        writer.Advance(1);
    }
}
