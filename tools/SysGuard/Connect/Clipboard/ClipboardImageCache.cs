namespace SysGuard.Connect;

/// <summary>Guarda uma cópia por oferta, com resgate único para cada destinatário autorizado.</summary>
internal sealed class ClipboardImageCache : IDisposable
{
    public const int MaxItems = 4;
    public const int DefaultMaxBytes = 2 * ClipboardProtocol.MaxOfferedImageBytes;

    private sealed record Entry(byte[] Png, DateTimeOffset ExpiresAt, HashSet<string> Recipients);

    private readonly object _gate = new();
    private readonly TimeSpan _ttl;
    private readonly int _maxBytes;
    private readonly System.Threading.Timer _expiry;
    private readonly Dictionary<string, Entry> _items = new(StringComparer.Ordinal);
    private int _bytes;
    private bool _disposed;

    public ClipboardImageCache(TimeSpan? ttl = null, int maxBytes = DefaultMaxBytes)
    {
        _ttl = ttl ?? TimeSpan.FromSeconds(60);
        _maxBytes = maxBytes;
        _expiry = new System.Threading.Timer(_ => Expire());
    }

    public int Count { get { lock (_gate) return _items.Count; } }
    public int Bytes { get { lock (_gate) return _bytes; } }

    public string? Add(byte[] png, DateTimeOffset now, IEnumerable<string> peerIds)
    {
        ArgumentNullException.ThrowIfNull(png);
        var recipients = new HashSet<string>(peerIds, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (_disposed || recipients.Count == 0 || png.Length == 0 || png.Length > _maxBytes) return null;
            Prune(now);
            while (_items.Count >= MaxItems || png.Length > _maxBytes - _bytes)
                Remove(_items.MinBy(pair => pair.Value.ExpiresAt).Key);

            string id = "i" + Guid.NewGuid().ToString("N")[..20];
            _items.Add(id, new Entry(png, now + _ttl, recipients));
            _bytes += png.Length;
            ConnectPerformance.CacheBytesChanged(png.Length);
            ScheduleExpiry();
            return id;
        }
    }

    public bool TryTake(string? id, string peerId, DateTimeOffset now, out byte[]? png)
    {
        png = null;
        lock (_gate)
        {
            if (id is null || !_items.TryGetValue(id, out var item)) return false;
            if (item.ExpiresAt <= now)
            {
                Remove(id);
                ScheduleExpiry();
                return false;
            }
            if (!item.Recipients.Remove(peerId)) return false;
            png = item.Png;
            if (item.Recipients.Count == 0)
            {
                Remove(id);
                ScheduleExpiry();
            }
            return true;
        }
    }

    public void Revoke(string peerId)
    {
        lock (_gate)
        {
            foreach (var (id, item) in _items)
                if (item.Recipients.Remove(peerId) && item.Recipients.Count == 0) Remove(id);
            ScheduleExpiry();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            ConnectPerformance.CacheBytesChanged(-_bytes);
            _bytes = 0;
            ScheduleExpiry();
        }
    }

    private void Remove(string id)
    {
        if (!_items.Remove(id, out var item)) return;
        _bytes -= item.Png.Length;
        ConnectPerformance.CacheBytesChanged(-item.Png.Length);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (id, item) in _items)
            if (item.ExpiresAt <= now) Remove(id);
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Prune(DateTimeOffset.UtcNow);
            ScheduleExpiry();
        }
    }

    private void ScheduleExpiry()
    {
        if (_disposed) return;
        var delay = _items.Count == 0
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromMilliseconds(Math.Max(1, (_items.Values.Min(item => item.ExpiresAt) - DateTimeOffset.UtcNow).TotalMilliseconds));
        _expiry.Change(delay, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _expiry.Dispose();
            Clear();
        }
    }
}
