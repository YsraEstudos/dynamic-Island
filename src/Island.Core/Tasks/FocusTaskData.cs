namespace Island.Core.Tasks;

/// <summary>Persisted snapshot of the focus task board. Lists are replaced as a unit when the board changes.</summary>
public sealed record FocusTaskData
{
    /// <summary>The tasks, pending and completed, in the order they were created.</summary>
    public IReadOnlyList<FocusTask> Tasks { get; init; } = Array.Empty<FocusTask>();

    /// <summary>The task bound to the current (or next) focus pomodoro, or null when no task is bound.</summary>
    public Guid? ActiveTaskId { get; init; }

    public static FocusTaskData Empty => new();
}
