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

    public bool Save(PomodoroTimerState state)
    {
        try
        {
            // Preserve unreadable snapshots rather than overwriting possibly recoverable user data.
            if (File.Exists(path) && Load() is null) return false;
            AtomicJsonFile.Write(path, state, Options);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public PomodoroTimerState? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var state = JsonSerializer.Deserialize<PomodoroTimerState>(File.ReadAllText(path), Options);
            return state is not null && AngryLiveState.IsConsistent(state) ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Clear()
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
