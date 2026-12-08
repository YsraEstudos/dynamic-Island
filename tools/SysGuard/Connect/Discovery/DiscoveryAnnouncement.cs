namespace SysGuard.Connect;

/// <summary>Sistema operacional declarado no anúncio. Informativo: o anúncio não é autenticado.</summary>
internal enum DiscoveryOs : byte
{
    Unknown = 0,
    Windows = 1,
    Android = 2,
    Linux = 3,
}

internal static class DiscoveryOsNames
{
    public static string Describe(DiscoveryOs os) => os switch
    {
        DiscoveryOs.Windows => "Windows",
        DiscoveryOs.Android => "Android",
        DiscoveryOs.Linux => "Linux",
        _ => "desconhecido",
    };

    public static bool IsDefined(byte value) => value is <= (byte)DiscoveryOs.Linux;
}

/// <summary>
/// Um anúncio de descoberta recebido. Tudo aqui é <b>não autenticado</b>: nome, versão e capacidades
/// são o que o outro lado disse, nada foi provado e nenhuma conexão existe. A tabela de pares guarda
/// isso separado do estado de confiança (que só o pareamento cria, em fase posterior).
/// </summary>
internal sealed record DiscoveryAnnouncement
{
    /// <summary>Identificador da instância do Connect (não é identidade criptográfica).</summary>
    public required Guid InstanceId { get; init; }

    /// <summary>Nome exibido do dispositivo (editável, sem relação com a chave).</summary>
    public required string Name { get; init; }

    /// <summary>Versão do protocolo de descoberta usada na codificação.</summary>
    public byte ProtocolVersion { get; init; } = DiscoveryCodec.ProtocolVersion;

    public ushort AppMajor { get; init; }

    public ushort AppMinor { get; init; }

    /// <summary>Porta TCP de serviço anunciada; 0 na prévia (não há serviço).</summary>
    public ushort ServicePort { get; init; }

    public ConnectCapability Capabilities { get; init; } = ConnectCapability.Preview;

    public DiscoveryOs Os { get; init; } = DiscoveryOs.Windows;

    public string AppVersion => AppMajor + "." + AppMinor;
}
