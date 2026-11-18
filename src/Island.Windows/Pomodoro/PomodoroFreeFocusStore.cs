using System.Text.Json;
using Island.Windows.Storage;

namespace Island.Windows.Pomodoro;

/// <summary>Durable, idempotent free-focus sessions, grouped by completion day and profile.</summary>
public sealed class PomodoroFreeFocusStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private readonly object _gate = new();

    public bool Record(string id, DateOnly day, string profile, TimeSpan duration, out TimeSpan total)
    {
        total = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(id) || duration < TimeSpan.Zero) return false;
        lock (_gate)
        {
            try
            {
                var records = Read();
                if (!records.Any(r => r.Id == id))
                {
                    records.Add(new Entry(id, day, profile, duration.Ticks));
                    AtomicJsonFile.Write(path, records, Options);
                }
                total = Sum(records, day, profile);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException)
            { return false; }
        }
    }

    public bool TryTotal(DateOnly day, string profile, out TimeSpan total)
    {
        lock (_gate)
        {
            try { total = Sum(Read(), day, profile); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException)
            { total = TimeSpan.Zero; return false; }
        }
    }

    private List<Entry> Read() => File.Exists(path)
        ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), Options) ?? throw new JsonException("Empty free-focus history")
        : [];

    private static TimeSpan Sum(List<Entry> records, DateOnly day, string profile) =>
        TimeSpan.FromTicks(records.Where(r => r.Day == day && r.Profile == profile).Sum(r => r.DurationTicks));

    private sealed record Entry(string Id, DateOnly Day, string Profile, long DurationTicks);
}
