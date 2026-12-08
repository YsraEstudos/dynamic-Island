using System.Net;

namespace SysGuard.Connect;

/// <summary>Resultado de aplicar um anúncio na tabela.</summary>
internal enum PeerUpdateResult
{
    /// <summary>Primeiro anúncio desta instância.</summary>
    Added,

    /// <summary>Dados da instância mudaram.</summary>
    Updated,

    /// <summary>Somente a validade da presença foi renovada.</summary>
    Refreshed,

    /// <summary>Tabela cheia: o anúncio é descartado, os pares já conhecidos continuam.</summary>
    RejectedCapacity,
}

/// <summary>
/// Um par como a tela mostra. Continua sendo <b>não autenticado</b>: nada aqui autoriza input,
/// clipboard ou arquivos — a confiança só nasce no pareamento.
/// </summary>
internal sealed record PeerSnapshot
{
    public required Guid InstanceId { get; init; }

    public required string Name { get; init; }

    public required IPAddress Address { get; init; }

    public required int Port { get; init; }

    /// <summary>Porta TCP de serviço anunciada pelo par (0 = sem agente).</summary>
    public ushort ServicePort { get; init; }

    /// <summary>
    /// ID público (SHA-256 do SPKI) quando o anúncio traz — o DNS-SD traz no TXT, o broadcast da
    /// prévia não. Serve só para a tela dizer "já pareado"; não autentica nada.
    /// </summary>
    public string PublicId { get; init; } = string.Empty;

    public required string AppVersion { get; init; }

    public required ConnectCapability Capabilities { get; init; }

    public required DiscoveryOs Os { get; init; }

    public required DateTimeOffset FirstSeenUtc { get; init; }

    public required DateTimeOffset LastSeenUtc { get; init; }

    public required int AnnounceCount { get; init; }

    public string CapabilityText => ConnectCapabilities.Describe(Capabilities);

    public string OsText => DiscoveryOsNames.Describe(Os);

    public TimeSpan Age(DateTimeOffset now) => now > LastSeenUtc ? now - LastSeenUtc : TimeSpan.Zero;

    public bool IsExpired(DateTimeOffset now, TimeSpan ttl) => Age(now) > ttl;
}

/// <summary>
/// Tabela de presença da descoberta: chaveada pela instância, expira por TTL e tem teto de linhas.
/// É deliberadamente uma classe pura (recebe o instante em cada chamada, não usa relógio interno e
/// não abre socket), para o teste cobrir expiração, limite e reaparecimento sem rede.
/// </summary>
internal sealed class PeerTable
{
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly TimeSpan _ttl;
    private readonly int _maxPeers;

    public PeerTable(TimeSpan ttl, int maxPeers)
    {
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl));
        if (maxPeers <= 0) throw new ArgumentOutOfRangeException(nameof(maxPeers));

        _ttl = ttl;
        _maxPeers = maxPeers;
    }

    public TimeSpan Ttl => _ttl;

    public int MaxPeers => _maxPeers;

    /// <summary>Linhas atualmente na tabela, incluindo as que já expiraram mas ainda não foram podadas.</summary>
    public int Count => _entries.Count;

    /// <summary>Aplica um anúncio; poda antes para não recusar por causa de linha vencida.</summary>
    public PeerUpdateResult Update(DiscoveryAnnouncement announcement, IPEndPoint source, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(announcement);
        ArgumentNullException.ThrowIfNull(source);

        Prune(now);

        if (_entries.TryGetValue(announcement.InstanceId, out var existing))
        {
            existing.LastSeenUtc = now;
            existing.AnnounceCount++;
            if (existing.Name == announcement.Name && existing.Address.Equals(source.Address)
                && existing.Port == source.Port && existing.ServicePort == announcement.ServicePort
                && existing.AppMajor == announcement.AppMajor && existing.AppMinor == announcement.AppMinor
                && existing.Capabilities == announcement.Capabilities && existing.Os == announcement.Os)
                return PeerUpdateResult.Refreshed;

            existing.Name = announcement.Name;
            existing.Address = source.Address;
            existing.Port = source.Port;
            existing.ServicePort = announcement.ServicePort;
            existing.AppMajor = announcement.AppMajor;
            existing.AppMinor = announcement.AppMinor;
            existing.Capabilities = announcement.Capabilities;
            existing.Os = announcement.Os;
            return PeerUpdateResult.Updated;
        }

        if (_entries.Count >= _maxPeers) return PeerUpdateResult.RejectedCapacity;

        _entries[announcement.InstanceId] = new Entry
        {
            InstanceId = announcement.InstanceId,
            Name = announcement.Name,
            Address = source.Address,
            Port = source.Port,
            ServicePort = announcement.ServicePort,
            AppMajor = announcement.AppMajor,
            AppMinor = announcement.AppMinor,
            Capabilities = announcement.Capabilities,
            Os = announcement.Os,
            FirstSeenUtc = now,
            LastSeenUtc = now,
            AnnounceCount = 1,
        };

        return PeerUpdateResult.Added;
    }

    /// <summary>Remove linhas vencidas e devolve quantas saíram.</summary>
    public int Prune(DateTimeOffset now)
    {
        if (_entries.Count == 0) return 0;

        int expired = 0;
        foreach (var (key, value) in _entries)
        {
            if (now - value.LastSeenUtc > _ttl && _entries.Remove(key)) expired++;
        }
        return expired;
    }

    /// <summary>Foto das linhas vivas, mais recentes primeiro.</summary>
    public IReadOnlyList<PeerSnapshot> Snapshot(DateTimeOffset now)
    {
        Prune(now);

        return _entries.Values
            .OrderByDescending(entry => entry.LastSeenUtc)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new PeerSnapshot
            {
                InstanceId = entry.InstanceId,
                Name = entry.Name,
                Address = entry.Address,
                Port = entry.Port,
                ServicePort = entry.ServicePort,
                AppVersion = entry.AppMajor + "." + entry.AppMinor,
                Capabilities = entry.Capabilities,
                Os = entry.Os,
                FirstSeenUtc = entry.FirstSeenUtc,
                LastSeenUtc = entry.LastSeenUtc,
                AnnounceCount = entry.AnnounceCount,
            })
            .ToList();
    }

    public void Clear() => _entries.Clear();

    private sealed class Entry
    {
        public required Guid InstanceId { get; init; }
        public required string Name { get; set; }
        public required IPAddress Address { get; set; }
        public required int Port { get; set; }
        public ushort ServicePort { get; set; }
        public int AppMajor { get; set; }
        public int AppMinor { get; set; }
        public required ConnectCapability Capabilities { get; set; }
        public required DiscoveryOs Os { get; set; }
        public required DateTimeOffset FirstSeenUtc { get; init; }
        public required DateTimeOffset LastSeenUtc { get; set; }
        public required int AnnounceCount { get; set; }
    }
}
