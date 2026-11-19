using System.Text.Json.Serialization;

namespace Island.Core.Tasks;

/// <summary>
/// A task the user works on during focus pomodoros. It does not belong to a calendar date: it stays pending until it is
/// completed, and the pomodoros dedicated to it are counted. At most one task is bound to the current focus at a time.
/// </summary>
/// <param name="Id">Stable identity used by the binding and by the stores.</param>
/// <param name="Title">What to do. Trimmed and never empty.</param>
/// <param name="CreatedAt">When the task was added.</param>
/// <param name="PlannedPomodoros">How many pomodoros the user expects to spend on it (1 to 24).</param>
/// <param name="PomodorosSpent">How many focus phases were finished while this task was bound.</param>
/// <param name="CompletedAt">When it was completed; null while it is pending.</param>
public sealed record FocusTask(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAt,
    int PlannedPomodoros = 1,
    int PomodorosSpent = 0,
    DateTimeOffset? CompletedAt = null)
{
    /// <summary>True once the user marked it as done. Derived so the JSON has a single source of truth.</summary>
    [JsonIgnore]
    public bool IsCompleted => CompletedAt is not null;

    /// <summary>Pomodoros still expected for this task; never negative.</summary>
    [JsonIgnore]
    public int PomodorosLeft => Math.Max(0, PlannedPomodoros - PomodorosSpent);
}
