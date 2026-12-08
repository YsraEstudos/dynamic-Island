namespace SysGuard.Connect;

/// <summary>Reserva lógica do espaço restante. O sistema de arquivos ainda pode ficar cheio por uso externo.</summary>
internal sealed class TransferDiskBudget : IDisposable
{
    private const long AllocationMargin = 64 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, long> Reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _root;
    private long _remaining;
    private int _recentWrites;

    private TransferDiskBudget(string root, long remaining)
    {
        _root = root;
        _remaining = remaining;
    }

    public static bool TryReserve(string path, long bytes, out TransferDiskBudget? budget)
    {
        budget = null;
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root)) return true;

        lock (Gate)
        {
            long available;
            try { available = new DriveInfo(root).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Pastas sem informação de volume continuam usando a validação na gravação.
                return true;
            }

            long current = Reserved.GetValueOrDefault(root);
            long requested = bytes + AllocationMargin;
            if (requested > available - current) return false;
            Reserved[root] = current + requested;
            budget = new TransferDiskBudget(root, requested);
            return true;
        }
    }

    public void Written(int bytes)
    {
        _recentWrites += bytes;
        if (_recentWrites < 4 * 1024 * 1024) return;
        lock (Gate) Release(Math.Min(_recentWrites, _remaining));
        _recentWrites = 0;
    }

    private void Release(long bytes)
    {
        if (bytes == 0) return;
        _remaining -= bytes;
        long balance = Reserved[_root] - bytes;
        if (balance == 0) Reserved.Remove(_root);
        else Reserved[_root] = balance;
    }

    public void Dispose()
    {
        lock (Gate) Release(_remaining);
    }
}
