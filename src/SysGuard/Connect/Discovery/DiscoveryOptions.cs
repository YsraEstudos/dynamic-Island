using System.Net;

namespace SysGuard.Connect;

/// <summary>Parâmetros da descoberta. Os padrões são os da prévia; a produção troca por DNS-SD.</summary>
internal sealed class DiscoveryOptions
{
    /// <summary>Porta UDP documentada da prévia (não é o protocolo final).</summary>
    public const int DefaultPort = 47653;

    /// <summary>Porta de escuta e de destino do anúncio.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>
    /// Porta TCP do agente anunciada junto com a descoberta (0 = sem agente, como na prévia da Fase 0).
    /// A descoberta continua sem autorizar nada: ela só diz onde tentar a sessão autenticada.
    /// </summary>
    public ushort ServicePort { get; init; }

    /// <summary>Nome exibido; por padrão o nome do computador.</summary>
    public string DeviceName { get; init; } = Environment.MachineName;

    /// <summary>Identificador desta instância (não é identidade criptográfica).</summary>
    public Guid InstanceId { get; init; } = Guid.NewGuid();

    /// <summary>Intervalo entre anúncios; o envio real aplica jitter de ±20%.</summary>
    public TimeSpan AnnounceInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Tempo até um par sem anúncio sumir da lista (presença, não conexão).</summary>
    public TimeSpan PresenceTtl { get; init; } = TimeSpan.FromSeconds(35);

    /// <summary>Teto de linhas na tabela de pares.</summary>
    public int MaxPeers { get; init; } = 64;

    /// <summary>Teto de pacotes por segundo por endereço de origem.</summary>
    public int MaxPacketsPerSecondPerSource { get; init; } = 20;

    /// <summary>
    /// Aceita loopback como origem. Só para diagnóstico e testes (duas instâncias na mesma máquina);
    /// a prévia real é LAN e não anuncia em loopback.
    /// </summary>
    public bool AllowLoopback { get; init; }

    /// <summary>Envia para o broadcast dirigido de cada interface utilizável.</summary>
    public bool SendToInterfaceBroadcast { get; init; } = true;

    /// <summary>Destinos extras (diagnóstico): permite duas instâncias em portas diferentes na mesma máquina.</summary>
    public IReadOnlyList<IPEndPoint> ExtraTargets { get; init; } = [];

    /// <summary>Filtro por nome/descrição/endereço da interface; vazio usa todas as utilizáveis.</summary>
    public IReadOnlyList<string> InterfaceFilters { get; init; } = [];

    /// <summary>Versão do app anunciada (maior/menor).</summary>
    public ushort AppMajor { get; init; }

    public ushort AppMinor { get; init; }

    public ConnectCapability Capabilities { get; init; } = ConnectCapability.Preview;

    /// <summary>ID público desta instalação (SHA-256 do SPKI). Vai no TXT do DNS-SD; não autentica nada.</summary>
    public string PublicId { get; init; } = string.Empty;

    /// <summary>Valida combinações que causariam laço ou envio sem destino.</summary>
    public bool TryValidate(out string? error)
    {
        error = null;
        if (Port is < 1 or > 65535)
        {
            error = "porta fora da faixa 1..65535";
            return false;
        }

        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            error = "nome do dispositivo vazio";
            return false;
        }

        if (AnnounceInterval < TimeSpan.FromMilliseconds(500))
        {
            error = "intervalo de anúncio agressivo demais (mínimo 500 ms)";
            return false;
        }

        if (PresenceTtl < TimeSpan.FromSeconds(1))
        {
            error = "TTL de presença curto demais (mínimo 1 s)";
            return false;
        }

        if (MaxPeers is < 1 or > 1024)
        {
            error = "teto de pares fora da faixa 1..1024";
            return false;
        }

        return true;
    }
}
