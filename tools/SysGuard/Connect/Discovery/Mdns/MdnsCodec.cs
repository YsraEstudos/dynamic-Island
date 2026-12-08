using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Tipos de registro usados pelo DNS-SD do Connect.</summary>
internal enum MdnsRecordType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Srv = 33,
    Any = 255,
}

/// <summary>Conteúdo de um registro já interpretado.</summary>
internal abstract record MdnsData;

internal sealed record MdnsPointerData(string Target) : MdnsData;

internal sealed record MdnsServiceData(ushort Priority, ushort Weight, ushort Port, string Target) : MdnsData;

internal sealed record MdnsTextData(IReadOnlyList<string> Values) : MdnsData;

internal sealed record MdnsAddressData(IPAddress Address) : MdnsData;

internal sealed record MdnsRecord(string Name, MdnsRecordType Type, uint Ttl, MdnsData Data);

internal sealed record MdnsQuestion(string Name, MdnsRecordType Type);

/// <summary>Mensagem DNS-SD decodificada (só o que o Connect usa: resposta autoritativa e consulta PTR).</summary>
internal sealed record MdnsMessage(ushort Id, bool IsResponse, IReadOnlyList<MdnsQuestion> Questions, IReadOnlyList<MdnsRecord> Answers);

/// <summary>
/// Codec mínimo de DNS-SD (mDNS): nomes com rótulos e compressão, PTR/SRV/TXT/A, com tetos de tamanho
/// e de contagem. Só o Connect fala este formato, mas ele é lido de fora da máquina — por isso a
/// decodificação trata ponteiro cíclico, nome grande demais, contagem absurda e rdata truncado.
/// </summary>
internal static class MdnsCodec
{
    public const ushort MulticastPort = 5353;
    public const int MaxDatagramBytes = 1500;
    public const int MaxNameBytes = 255;
    public const int MaxLabelBytes = 63;
    public const int MaxRecordsPerSection = 64;
    public const int MaxTxtValues = 12;
    public const int MaxTxtValueChars = 200;
    private const int MaxCompressionJumps = 32;

    private const ushort FlagResponse = 0x8400;   // QR=1, AA=1
    private const ushort FlagQuery = 0x0000;
    private const ushort ClassIn = 1;
    private const ushort CacheFlush = 0x8000;

    /// <summary>Monta uma resposta autoritativa com os registros informados.</summary>
    public static byte[] EncodeResponse(IReadOnlyList<MdnsRecord> answers, ushort id = 0)
    {
        ArgumentNullException.ThrowIfNull(answers);
        if (answers.Count > MaxRecordsPerSection) throw new ArgumentOutOfRangeException(nameof(answers));

        var writer = new ArrayBufferWriter<byte>(512);
        WriteUInt16(writer, id);
        WriteUInt16(writer, FlagResponse);
        WriteUInt16(writer, 0);                       // qdcount
        WriteUInt16(writer, (ushort)answers.Count);   // ancount
        WriteUInt16(writer, 0);                       // nscount
        WriteUInt16(writer, 0);                       // arcount

        foreach (var record in answers) WriteRecord(writer, record);

        var packet = writer.WrittenSpan.ToArray();
        if (packet.Length > MaxDatagramBytes) throw new InvalidOperationException("resposta mDNS grande demais");
        return packet;
    }

    /// <summary>Monta uma consulta PTR/ANY para o nome informado.</summary>
    public static byte[] EncodeQuestion(string name, MdnsRecordType type = MdnsRecordType.Ptr, bool unicastResponse = false)
    {
        var writer = new ArrayBufferWriter<byte>(128);
        WriteUInt16(writer, 0);
        WriteUInt16(writer, FlagQuery);
        WriteUInt16(writer, 1);
        WriteUInt16(writer, 0);
        WriteUInt16(writer, 0);
        WriteUInt16(writer, 0);

        WriteName(writer, name);
        WriteUInt16(writer, (ushort)type);
        WriteUInt16(writer, (ushort)(ClassIn | (unicastResponse ? 0x8000 : 0)));

        var packet = writer.WrittenSpan.ToArray();
        if (packet.Length > MaxDatagramBytes) throw new InvalidOperationException("consulta mDNS grande demais");
        return packet;
    }

    public static bool TryDecode(ReadOnlySpan<byte> datagram, out MdnsMessage? message, out string? error)
    {
        message = null;
        error = null;

        if (datagram.Length < 12)
        {
            error = "pacote menor que o cabeçalho DNS";
            return false;
        }

        if (datagram.Length > MaxDatagramBytes * 4)
        {
            error = "pacote grande demais";
            return false;
        }

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]);
        bool isResponse = (flags & 0x8000) != 0;
        int questions = BinaryPrimitives.ReadUInt16BigEndian(datagram[4..]);
        int answers = BinaryPrimitives.ReadUInt16BigEndian(datagram[6..]);
        int authority = BinaryPrimitives.ReadUInt16BigEndian(datagram[8..]);
        int additional = BinaryPrimitives.ReadUInt16BigEndian(datagram[10..]);

        if (questions > MaxRecordsPerSection || answers > MaxRecordsPerSection
            || authority > MaxRecordsPerSection || additional > MaxRecordsPerSection)
        {
            error = "contagem de registros acima do teto";
            return false;
        }

        int offset = 12;

        var questionList = new List<MdnsQuestion>(questions);
        for (int index = 0; index < questions; index++)
        {
            if (!TryReadName(datagram, ref offset, out string? name, out error)) return false;
            if (offset + 4 > datagram.Length)
            {
                error = "pergunta truncada";
                return false;
            }

            var type = (MdnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(datagram[offset..]);
            offset += 4;

            questionList.Add(new MdnsQuestion(name!, type));
        }

        // Autoridade e adicional são pulados de propósito: não usamos e não validamos o conteúdo.
        var answerList = new List<MdnsRecord>(answers);
        for (int index = 0; index < answers; index++)
        {
            if (!TryReadRecord(datagram, ref offset, out var record, out error)) return false;
            if (record is not null) answerList.Add(record);
        }

        message = new MdnsMessage(id, isResponse, questionList, answerList);
        return true;
    }

    /// <summary>Escreve um nome DNS sem compressão (mais simples e sempre válido).</summary>
    public static void WriteName(IBufferWriter<byte> writer, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("nome vazio", nameof(name));

        var normalized = name.TrimEnd('.');
        int total = 0;

        foreach (var label in normalized.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > MaxLabelBytes) throw new ArgumentException("rótulo inválido: " + label, nameof(name));

            total += bytes.Length + 1;
            if (total > MaxNameBytes) throw new ArgumentException("nome grande demais", nameof(name));

            var span = writer.GetSpan(bytes.Length + 1);
            span[0] = (byte)bytes.Length;
            bytes.CopyTo(span[1..]);
            writer.Advance(bytes.Length + 1);
        }

        var end = writer.GetSpan(1);
        end[0] = 0;
        writer.Advance(1);
    }

    /// <summary>Lê um nome com compressão, com limite de saltos e de tamanho.</summary>
    public static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string? name, out string? error)
    {
        name = null;
        error = null;

        var labels = new List<string>(4);
        int position = offset;
        int jumps = 0;
        int totalBytes = 0;
        int? finalOffset = null;
        var visited = new HashSet<int>();

        while (true)
        {
            if (position >= packet.Length)
            {
                error = "nome truncado";
                return false;
            }

            byte length = packet[position];

            if (length == 0)
            {
                position++;
                break;
            }

            // Ponteiro de compressão: 11xxxxxx xxxxxxxx.
            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length)
                {
                    error = "ponteiro de compressão truncado";
                    return false;
                }

                int target = ((length & 0x3F) << 8) | packet[position + 1];
                if (target >= packet.Length || !visited.Add(target))
                {
                    error = "ponteiro de compressão inválido";
                    return false;
                }

                if (++jumps > MaxCompressionJumps)
                {
                    error = "ponteiro de compressão em ciclo";
                    return false;
                }

                finalOffset ??= position + 2;
                position = target;
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                error = "rótulo com bits reservados";
                return false;
            }

            if (position + 1 + length > packet.Length)
            {
                error = "rótulo truncado";
                return false;
            }

            totalBytes += length + 1;
            if (totalBytes > MaxNameBytes)
            {
                error = "nome grande demais";
                return false;
            }

            labels.Add(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position += 1 + length;
        }

        offset = finalOffset ?? position;
        name = string.Join('.', labels) + ".";
        return true;
    }

    private static void WriteRecord(IBufferWriter<byte> writer, MdnsRecord record)
    {
        WriteName(writer, record.Name);
        WriteUInt16(writer, (ushort)record.Type);

        if (!TryWriteData(record, out var data, out var classValue)) throw new ArgumentException("registro inválido: " + record.Type);

        WriteUInt16(writer, classValue);
        WriteUInt32(writer, record.Ttl);
        WriteUInt16(writer, (ushort)data.Length);

        var span = writer.GetSpan(data.Length);
        data.CopyTo(span);
        writer.Advance(data.Length);
    }

    private static bool TryWriteData(MdnsRecord record, out byte[] data, out ushort classValue)
    {
        classValue = ClassIn | CacheFlush;
        data = [];

        switch (record.Data)
        {
            case MdnsPointerData pointer:
            {
                var buffer = new ArrayBufferWriter<byte>(64);
                WriteName(buffer, pointer.Target);
                data = buffer.WrittenSpan.ToArray();
                return true;
            }

            case MdnsServiceData service:
            {
                var buffer = new ArrayBufferWriter<byte>(96);
                WriteUInt16(buffer, service.Priority);
                WriteUInt16(buffer, service.Weight);
                WriteUInt16(buffer, service.Port);
                WriteName(buffer, service.Target);
                data = buffer.WrittenSpan.ToArray();
                return true;
            }

            case MdnsTextData text:
            {
                var buffer = new ArrayBufferWriter<byte>(256);
                foreach (var value in text.Values)
                {
                    var bytes = Encoding.UTF8.GetBytes(value);
                    if (bytes.Length > 255) return false;

                    var span = buffer.GetSpan(bytes.Length + 1);
                    span[0] = (byte)bytes.Length;
                    bytes.CopyTo(span[1..]);
                    buffer.Advance(bytes.Length + 1);
                }

                if (buffer.WrittenCount == 0)
                {
                    var empty = buffer.GetSpan(1);
                    empty[0] = 0;
                    buffer.Advance(1);
                }

                data = buffer.WrittenSpan.ToArray();
                return true;
            }

            case MdnsAddressData address when address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork:
                data = address.Address.GetAddressBytes();
                classValue = ClassIn | CacheFlush;
                return true;

            default:
                return false;
        }
    }

    private static bool TryReadRecord(ReadOnlySpan<byte> packet, ref int offset, out MdnsRecord? record, out string? error)
    {
        record = null;
        error = null;

        if (!TryReadName(packet, ref offset, out string? name, out error)) return false;

        if (offset + 10 > packet.Length)
        {
            error = "registro truncado";
            return false;
        }

        var type = (MdnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        offset += 2;
        offset += 2; // classe (com o bit de cache-flush)
        uint ttl = BinaryPrimitives.ReadUInt32BigEndian(packet[offset..]);
        offset += 4;
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        offset += 2;

        if (length < 0 || offset + length > packet.Length)
        {
            error = "rdata truncado";
            return false;
        }

        int dataOffset = offset;
        var data = packet.Slice(offset, length);
        offset += length;

        MdnsData? parsed = type switch
        {
            MdnsRecordType.Ptr => TryReadNameAt(packet, dataOffset, out var target) ? new MdnsPointerData(target!) : null,
            MdnsRecordType.Srv => TryReadService(packet, dataOffset, out var service) ? service : null,
            MdnsRecordType.Txt => TryReadText(data, out var text) ? text : null,
            MdnsRecordType.A => length == 4 ? new MdnsAddressData(new IPAddress(data)) : null,
            _ => null,
        };

        // TTL absurdo (ou zero) é normalizado: quem decide a expiração é a presença local.
        if (parsed is null)
        {
            error = "registro " + type + " ilegível";
            return false;
        }

        record = new MdnsRecord(name!, type, Math.Min(ttl, 86_400), parsed);
        return true;
    }

    private static bool TryReadNameAt(ReadOnlySpan<byte> packet, int dataOffset, out string? name)
    {
        name = null;
        if (dataOffset < 12 || dataOffset >= packet.Length) return false;

        int cursor = dataOffset;
        return TryReadName(packet, ref cursor, out name, out _);
    }

    private static bool TryReadService(ReadOnlySpan<byte> packet, int dataOffset, out MdnsServiceData? service)
    {
        service = null;
        if (dataOffset + 7 > packet.Length) return false;

        var data = packet[dataOffset..];
        ushort priority = BinaryPrimitives.ReadUInt16BigEndian(data);
        ushort weight = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);

        int cursor = dataOffset + 6;
        if (!TryReadName(packet, ref cursor, out string? target, out _) || target is null) return false;

        service = new MdnsServiceData(priority, weight, port, target);
        return true;
    }

    private static bool TryReadText(ReadOnlySpan<byte> data, out MdnsTextData? text)
    {
        text = null;
        var values = new List<string>(4);
        int offset = 0;

        while (offset < data.Length)
        {
            int length = data[offset];
            offset++;
            if (offset + length > data.Length) return false;
            if (values.Count >= MaxTxtValues) break;

            var value = Encoding.UTF8.GetString(data.Slice(offset, length));
            if (value.Length > MaxTxtValueChars) return false;

            values.Add(value);
            offset += length;
        }

        text = new MdnsTextData(values);
        return true;
    }

    private static void WriteUInt16(IBufferWriter<byte> writer, ushort value)
    {
        var span = writer.GetSpan(2);
        BinaryPrimitives.WriteUInt16BigEndian(span, value);
        writer.Advance(2);
    }

    private static void WriteUInt32(IBufferWriter<byte> writer, uint value)
    {
        var span = writer.GetSpan(4);
        BinaryPrimitives.WriteUInt32BigEndian(span, value);
        writer.Advance(4);
    }
}
