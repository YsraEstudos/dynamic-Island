using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Codificação do anúncio de descoberta (protocolo v1 da prévia). Binário com tamanho fixo de campos e
/// nome com teto, porque a única coisa que chega de fora é um datagrama UDP e ele não é confiável:
/// todos os limites são verificados <b>antes</b> de qualquer alocação proporcional ao conteúdo.
///
/// Layout (big-endian):
/// <code>
/// 0..3   magia "GCPY"
/// 4      versão do protocolo (1)
/// 5      tipo (1 = ANNOUNCE)
/// 6      sistema operacional (0..3)
/// 7      flags reservadas (precisa ser 0)
/// 8..9   versão maior do app
/// 10..11 versão menor do app
/// 12..13 porta de serviço (0 na prévia)
/// 14..29 identificador da instância (16 bytes)
/// 30     tamanho do nome em bytes (1..64)
/// 31..   nome em UTF-8
/// +0..1  capacidades (bitmask)
/// </code>
/// Este codec não autentica nada: um anúncio válido só significa "um datagrama bem formado chegou".
/// </summary>
internal static class DiscoveryCodec
{
    public const int ProtocolVersion = 1;
    public const int MaxDatagramBytes = 512;
    public const int MaxNameBytes = 64;

    /// <summary>
    /// Tamanho fixo do datagrama sem o nome: <see cref="NameOffset"/> mais os 2 bytes de capacidades
    /// no fim. Serve para checar o tamanho exato antes de ler o nome.
    /// </summary>
    public const int HeaderBytes = 33;

    public const byte KindAnnounce = 1;

    private const int VersionOffset = 4;
    private const int KindOffset = 5;
    private const int OsOffset = 6;
    private const int FlagsOffset = 7;
    private const int AppMajorOffset = 8;
    private const int AppMinorOffset = 10;
    private const int ServicePortOffset = 12;
    private const int InstanceIdOffset = 14;
    private const int NameLengthOffset = 30;

    /// <summary>Onde o nome em UTF-8 começa (o cabeçalho fixo termina aqui; capacidades fecham o datagrama).</summary>
    public const int NameOffset = 31;

    private static ReadOnlySpan<byte> Magic => "GCPY"u8;

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Motivos de recusa: texto estável, aparece no log e nos testes.
    public const string ErrorTooShort = "datagrama menor que o cabeçalho";
    public const string ErrorTooLong = "datagrama maior que o teto";
    public const string ErrorMagic = "magia inválida";
    public const string ErrorVersion = "versão de protocolo não suportada";
    public const string ErrorKind = "tipo de mensagem desconhecido";
    public const string ErrorFlags = "flags reservadas não zeradas";
    public const string ErrorOs = "sistema operacional desconhecido";
    public const string ErrorNameLength = "tamanho de nome fora do limite";
    public const string ErrorNameEncoding = "nome não é UTF-8 válido";
    public const string ErrorNameContent = "nome vazio ou com caracteres de controle";
    public const string ErrorLength = "tamanho do datagrama não corresponde ao conteúdo";
    public const string ErrorInstanceId = "identificador de instância vazio";

    /// <summary>Lê um datagrama. Devolve false (e o motivo) em qualquer desvio do formato.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> datagram, out DiscoveryAnnouncement? announcement, out string? error)
    {
        announcement = null;
        error = null;

        if (datagram.Length < HeaderBytes)
        {
            error = ErrorTooShort;
            return false;
        }

        if (datagram.Length > MaxDatagramBytes)
        {
            error = ErrorTooLong;
            return false;
        }

        if (!datagram[..Magic.Length].SequenceEqual(Magic))
        {
            error = ErrorMagic;
            return false;
        }

        if (datagram[VersionOffset] != ProtocolVersion)
        {
            error = ErrorVersion;
            return false;
        }

        if (datagram[KindOffset] != KindAnnounce)
        {
            error = ErrorKind;
            return false;
        }

        if (datagram[FlagsOffset] != 0)
        {
            error = ErrorFlags;
            return false;
        }

        if (!DiscoveryOsNames.IsDefined(datagram[OsOffset]))
        {
            error = ErrorOs;
            return false;
        }

        int nameLength = datagram[NameLengthOffset];
        if (nameLength is < 1 or > MaxNameBytes)
        {
            error = ErrorNameLength;
            return false;
        }

        // A soma precisa fechar exatamente: byte sobrando é mensagem malformada, não campo futuro.
        if (datagram.Length != HeaderBytes + nameLength)
        {
            error = ErrorLength;
            return false;
        }

        string name;
        try
        {
            name = StrictUtf8.GetString(datagram.Slice(NameOffset, nameLength));
        }
        catch (DecoderFallbackException)
        {
            error = ErrorNameEncoding;
            return false;
        }

        name = name.Trim();
        if (name.Length == 0 || name.Any(char.IsControl))
        {
            error = ErrorNameContent;
            return false;
        }

        var instanceId = new Guid(datagram.Slice(InstanceIdOffset, 16));
        if (instanceId == Guid.Empty)
        {
            error = ErrorInstanceId;
            return false;
        }

        announcement = new DiscoveryAnnouncement
        {
            InstanceId = instanceId,
            Name = name,
            ProtocolVersion = datagram[VersionOffset],
            Os = (DiscoveryOs)datagram[OsOffset],
            AppMajor = ReadUInt16(datagram, AppMajorOffset),
            AppMinor = ReadUInt16(datagram, AppMinorOffset),
            ServicePort = ReadUInt16(datagram, ServicePortOffset),
            Capabilities = (ConnectCapability)ReadUInt16(datagram, NameOffset + nameLength),
        };

        return true;
    }

    /// <summary>Monta o datagrama do anúncio; recusa (false + motivo) em vez de truncar em silêncio.</summary>
    public static bool TryEncode(DiscoveryAnnouncement announcement, out byte[]? datagram, out string? error)
    {
        datagram = null;
        error = null;

        ArgumentNullException.ThrowIfNull(announcement);

        if (announcement.InstanceId == Guid.Empty)
        {
            error = ErrorInstanceId;
            return false;
        }

        if (!DiscoveryOsNames.IsDefined((byte)announcement.Os))
        {
            error = ErrorOs;
            return false;
        }

        string name = (announcement.Name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Any(char.IsControl))
        {
            error = ErrorNameContent;
            return false;
        }

        int nameBytes = StrictUtf8.GetByteCount(name);
        if (nameBytes is < 1 or > MaxNameBytes)
        {
            error = ErrorNameLength;
            return false;
        }

        int length = HeaderBytes + nameBytes;
        if (length > MaxDatagramBytes)
        {
            error = ErrorTooLong;
            return false;
        }

        var buffer = new byte[length];
        Magic.CopyTo(buffer);
        buffer[VersionOffset] = ProtocolVersion;
        buffer[KindOffset] = KindAnnounce;
        buffer[OsOffset] = (byte)announcement.Os;
        buffer[FlagsOffset] = 0;
        WriteUInt16(buffer, AppMajorOffset, announcement.AppMajor);
        WriteUInt16(buffer, AppMinorOffset, announcement.AppMinor);
        WriteUInt16(buffer, ServicePortOffset, announcement.ServicePort);
        announcement.InstanceId.TryWriteBytes(buffer.AsSpan(InstanceIdOffset, 16));
        buffer[NameLengthOffset] = (byte)nameBytes;
        StrictUtf8.GetBytes(name, buffer.AsSpan(NameOffset, nameBytes));
        WriteUInt16(buffer, NameOffset + nameBytes, (ushort)announcement.Capabilities);

        datagram = buffer;
        return true;
    }

    private static void WriteUInt16(Span<byte> buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value >> 8);
        buffer[offset + 1] = (byte)value;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> buffer, int offset) =>
        (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
}
