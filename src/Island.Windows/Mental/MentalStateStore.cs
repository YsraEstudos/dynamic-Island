using System.Text.Json;
using Island.Core.Mental;
using Island.Windows.Storage;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Mental;

/// <summary>Atomic JSON store for <see cref="MentalStateSnapshot"/> at %LocalAppData%\DynamicIsland\mental-state.json.</summary>
public sealed class MentalStateStore : IDisposable
{
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<MentalStateStore>? _log;
    private readonly object _writeLock = new();
    private MentalStateSnapshot? _lastSavedSnapshot;
    private MentalStateSnapshot? _pendingSnapshot;
    private Timer? _debounceTimer;
    private DateTimeOffset _lastWriteUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public MentalStateStore(string? path = null, ILogger<MentalStateStore>? log = null)
    {
        _path = path ?? DefaultPath;
        _log = log;
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "mental-state.json");

    public MentalStateSnapshot? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            string json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<MentalStateSnapshot>(json, JsonOptions);
            lock (_writeLock) _lastSavedSnapshot = loaded;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.LogWarning(ex, "Could not load mental state from {Path}; starting fresh.", _path);
            return null;
        }
    }

    public void Save(MentalStateSnapshot snapshot)
    {
        lock (_writeLock)
        {
            CancelDebounceLocked();
            _pendingSnapshot = null;
            WriteCoreLocked(snapshot);
        }
    }

    /// <summary>
    /// Persists immediately for meaningful state changes (decisions, debts, bans, session transitions, depletion)
    /// and debounces intermediate consumption ticks to at most once every 5 seconds to reduce SSD writes.
    /// </summary>
    public void SaveDebounced(MentalStateSnapshot snapshot)
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                WriteCoreLocked(snapshot);
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (ShouldWriteImmediatelyLocked(snapshot, now))
            {
                CancelDebounceLocked();
                _pendingSnapshot = null;
                WriteCoreLocked(snapshot);
                return;
            }

            _pendingSnapshot = snapshot;
            if (_debounceTimer is null)
            {
                TimeSpan elapsed = now - _lastWriteUtc;
                TimeSpan delay = elapsed >= DebounceWindow ? TimeSpan.Zero : DebounceWindow - elapsed;
                _debounceTimer = new Timer(_ => Flush(), null, delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Flush()
    {
        lock (_writeLock)
        {
            CancelDebounceLocked();
            if (_pendingSnapshot is { } pending)
            {
                _pendingSnapshot = null;
                WriteCoreLocked(pending);
            }
        }
    }

    private bool ShouldWriteImmediatelyLocked(MentalStateSnapshot next, DateTimeOffset now)
    {
        if (_lastSavedSnapshot is not { } prev) return true;
        if (now - _lastWriteUtc >= DebounceWindow) return true;
        if (next.SecondsRemaining <= 0 && prev.SecondsRemaining > 0) return true;
        if (!string.Equals(next.TwitterBannedUntilUtc, prev.TwitterBannedUntilUtc, StringComparison.Ordinal)) return true;

        var prevSession = prev.TwitterSession ?? TwitterSessionState.Inactive;
        var nextSession = next.TwitterSession ?? TwitterSessionState.Inactive;
        if (prevSession.Active != nextSession.Active
            || !string.Equals(prevSession.SessionId, nextSession.SessionId, StringComparison.Ordinal)
            || prevSession.TwitterSeen != nextSession.TwitterSeen
            || !string.Equals(prevSession.PauseReason, nextSession.PauseReason, StringComparison.Ordinal))
            return true;

        if (!string.Equals(next.WindowStart, prev.WindowStart, StringComparison.Ordinal)
            || !string.Equals(next.WindowEnd, prev.WindowEnd, StringComparison.Ordinal))
            return true;

        if (next.Despair != prev.Despair) return true;
        if (next.BrainHistory.Count != prev.BrainHistory.Count) return true;
        if (!DebtsEqual(next.Debts, prev.Debts)) return true;

        return false;
    }

    private static bool DebtsEqual(IReadOnlyList<DebtEntry> a, IReadOnlyList<DebtEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private void WriteCoreLocked(MentalStateSnapshot snapshot)
    {
        try
        {
            AtomicJsonFile.Write(_path, snapshot, JsonOptions);
            _lastSavedSnapshot = snapshot;
            _lastWriteUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.LogWarning(ex, "Could not save mental state to {Path}.", _path);
        }
    }

    private void CancelDebounceLocked()
    {
        try { _debounceTimer?.Dispose(); } catch { }
        _debounceTimer = null;
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelDebounceLocked();
            if (_pendingSnapshot is { } pending)
            {
                _pendingSnapshot = null;
                WriteCoreLocked(pending);
            }
        }
    }
}
