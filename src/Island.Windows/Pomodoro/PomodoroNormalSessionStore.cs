using System.Text.Json;
using System.Text.Json.Serialization;
using Island.Core.Pomodoro;
using Island.Windows.Storage;

namespace Island.Windows.Pomodoro;

/// <summary>Crash-safe snapshot of a normal Pomodoro session.</summary>
public sealed class PomodoroNormalSessionStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    // Last known readability of the snapshot file, validated by Load() (and refreshed by Save/Clear).
    // Save checks existence and this cached validity/stamp instead of re-reading and parsing the file each write.
    private bool? _snapshotReadable;
    private long _knownLength = -1;
    private DateTime _knownWriteUtc;

    public bool Save(PomodoroTimerState state)
    {
        try
        {
            // Preserve unreadable snapshots rather than overwriting possibly recoverable user data.
            if (!CanOverwrite()) return false;
            AtomicJsonFile.Write(path, state, Options);
            RecordFile(path, readable: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public PomodoroTimerState? Load()
    {
        long length = -1;
        DateTime writeUtc = default;
        bool stamped = false;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                _snapshotReadable = true;
                _knownLength = -1;
                _knownWriteUtc = default;
                return null;
            }
            length = file.Length;
            writeUtc = file.LastWriteTimeUtc;
            stamped = true;
            var state = JsonSerializer.Deserialize<PomodoroTimerState>(File.ReadAllText(path), Options);
            bool valid = state is not null && AngryLiveState.IsConsistent(state);
            _snapshotReadable = valid;
            _knownLength = length;
            _knownWriteUtc = writeUtc;
            return valid ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _snapshotReadable = false;
            if (stamped)
            {
                _knownLength = length;
                _knownWriteUtc = writeUtc;
            }
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(path);
            _snapshotReadable = true;
            _knownLength = -1;
            _knownWriteUtc = default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool CanOverwrite()
    {
        if (!File.Exists(path)) return true;
        if (_snapshotReadable is { } readable)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length == _knownLength && file.LastWriteTimeUtc == _knownWriteUtc)
                    return readable;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        // Unknown or externally changed snapshot: validate it once, then the cached result is reused.
        return Load() is not null;
    }

    private void RecordFile(string filePath, bool readable)
    {
        _snapshotReadable = readable;
        try
        {
            var file = new FileInfo(filePath);
            if (file.Exists)
            {
                _knownLength = file.Length;
                _knownWriteUtc = file.LastWriteTimeUtc;
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _knownLength = -1;
        _knownWriteUtc = default;
    }
}
