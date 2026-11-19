using Island.Core.Pomodoro;

namespace Island.Core.Tasks;

/// <summary>
/// What the user asked to review when a focus ended: the task that was bound to it, plus the plan position it belonged to.
/// </summary>
/// <param name="Task">The task bound to the focus that just ended, with its pomodoro count already updated.</param>
/// <param name="Cycle">1-based pomodoro of the plan the focus belonged to; 0 when no plan was active.</param>
/// <param name="TotalCycles">Pomodoros in the plan; 0 when no plan was active.</param>
public sealed record FocusTaskReview(FocusTask Task, int Cycle, int TotalCycles)
{
    /// <summary>True while the review belongs to a numbered plan.</summary>
    public bool IsPlan => TotalCycles > 0;
}
