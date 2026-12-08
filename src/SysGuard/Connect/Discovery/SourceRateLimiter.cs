using System.Net;

namespace SysGuard.Connect;

/// <summary>
/// Limitador por origem da descoberta: um par com bug (ou um script na mesma rede) não pode inundar a
/// tabela de pares, encher o log ou consumir CPU. Janela fixa por endereço, com teto global de
/// endereços rastreados — os pacotes acima do limite são descartados, não respondidos.
/// </summary>
internal sealed class SourceRateLimiter
{
    private readonly int _maxPerWindow;
    private readonly TimeSpan _window;
    private readonly int _maxSources;
    private readonly Dictionary<IPAddress, Bucket> _buckets = [];

    public SourceRateLimiter(int maxPerWindow = 20, TimeSpan? window = null, int maxSources = 256)
    {
        if (maxPerWindow <= 0) throw new ArgumentOutOfRangeException(nameof(maxPerWindow));
        if (maxSources <= 0) throw new ArgumentOutOfRangeException(nameof(maxSources));

        _maxPerWindow = maxPerWindow;
        _window = window ?? TimeSpan.FromSeconds(1);
        _maxSources = maxSources;
    }

    public int SourceCount => _buckets.Count;

    /// <summary>True quando a origem ainda tem cota nesta janela.</summary>
    public bool TryAcquire(IPAddress source, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!_buckets.TryGetValue(source, out var bucket))
        {
            if (_buckets.Count >= _maxSources) Purge(now);
            // Mesmo depois da limpeza, no teto: origem nova é recusada em vez de despejar uma antiga.
            if (_buckets.Count >= _maxSources) return false;

            bucket = new Bucket { WindowStart = now };
            _buckets[source] = bucket;
        }
        else if (now - bucket.WindowStart >= _window)
        {
            bucket.WindowStart = now;
            bucket.Count = 0;
        }

        if (bucket.Count >= _maxPerWindow) return false;

        bucket.Count++;
        return true;
    }

    /// <summary>Remove janelas antigas (um endereço que sumiu não fica ocupando vaga para sempre).</summary>
    public void Purge(DateTimeOffset now)
    {
        var stale = _buckets
            .Where(pair => now - pair.Value.WindowStart >= _window + _window)
            .Select(pair => pair.Key)
            .ToList();

        foreach (var address in stale) _buckets.Remove(address);
    }

    public void Clear() => _buckets.Clear();

    private sealed class Bucket
    {
        public DateTimeOffset WindowStart { get; set; }
        public int Count { get; set; }
    }
}
