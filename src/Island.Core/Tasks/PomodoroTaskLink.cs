using Island.Core.Pomodoro;

namespace Island.Core.Tasks;

/// <summary>
/// Connects focus pomodoros to the task board. A task may be bound at any moment, including while a focus is already
/// counting down; when that focus ends, the pomodoro is counted for the task and a review is raised asking whether the
/// task was completed and, when it was not, whether it should carry over to the next pomodoro.
/// The link observes the timer and never changes its phase or remaining time.
/// Thread-safe; events are raised on the thread that changed the state (the timer's scheduler thread for a transition).
/// </summary>
public sealed class PomodoroTaskLink : IDisposable
{
    private readonly PomodoroTimer _timer;
    private readonly FocusTaskBoard _board;
    private readonly object _gate = new();
    private FocusTaskReview? _pendingReview;
    private bool _disposed;

    public PomodoroTaskLink(PomodoroTimer timer, FocusTaskBoard board)
    {
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _board = board ?? throw new ArgumentNullException(nameof(board));
        _timer.Transitioned += OnTransitioned;
    }

    /// <summary>The task list and the current binding.</summary>
    public FocusTaskBoard Board => _board;

    /// <summary>The task bound to the current or next pomodoro, or null.</summary>
    public FocusTask? ActiveTask => _board.Active;

    /// <summary>The review raised by the last focus that ended and was not answered yet, or null.</summary>
    public FocusTaskReview? PendingReview
    {
        get
        {
            lock (_gate) return _pendingReview;
        }
    }

    /// <summary>Raised when a focus ends with a bound task, on the timer's thread.</summary>
    public event Action<FocusTaskReview>? ReviewRequested;

    /// <summary>Raised when a pending review stops being pending, however it was answered or discarded.</summary>
    public event Action? ReviewResolved;

    /// <summary>Raised after a task is bound to the pomodoro, on the thread that asked for it.</summary>
    public event Action<FocusTask>? TaskAssigned;

    /// <summary>Raised after a task is marked as completed (by the user or by the review).</summary>
    public event Action<FocusTask>? TaskCompleted;

    /// <summary>
    /// Binds a pending task to the pomodoro, even one already running. Replaces the previous binding and discards a
    /// pending review of a different task. Returns false when the task does not exist or is completed.
    /// </summary>
    public bool Assign(Guid taskId)
    {
        if (!_board.Assign(taskId)) return false;
        ClearReview();
        if (_board.Find(taskId) is { } task) TaskAssigned?.Invoke(task);
        return true;
    }

    /// <summary>Marks a task as completed and clears a pending review about it.</summary>
    public bool CompleteTask(Guid taskId)
    {
        if (!_board.Complete(taskId)) return false;
        if (PendingReview?.Task.Id == taskId) ClearReview();
        if (_board.Find(taskId) is { } task) TaskCompleted?.Invoke(task);
        return true;
    }

    /// <summary>
    /// Answers the pending review: <paramref name="completed"/> marks the task as done; otherwise
    /// <paramref name="carryOver"/> keeps it bound to the next pomodoro, and both false leaves it pending and unbound.
    /// Returns false when there was nothing to answer.
    /// </summary>
    public bool ResolveReview(bool completed, bool carryOver)
    {
        FocusTaskReview? review;
        lock (_gate)
        {
            review = _pendingReview;
            _pendingReview = null;
        }

        if (review is null) return false;
        if (completed)
        {
            if (_board.Complete(review.Task.Id) && _board.Find(review.Task.Id) is { } done) TaskCompleted?.Invoke(done);
        }
        else if (!carryOver)
        {
            _board.ClearActive();
        }

        ReviewResolved?.Invoke();
        return true;
    }

    /// <summary>Answers "yes, I completed it".</summary>
    public bool MarkReviewCompleted() => ResolveReview(completed: true, carryOver: false);

    /// <summary>Answers "not yet, keep it for the next pomodoro".</summary>
    public bool KeepForNextPomodoro() => ResolveReview(completed: false, carryOver: true);

    /// <summary>Answers "not yet, but do not carry it over". The task stays pending in the list.</summary>
    public bool ReleaseReview() => ResolveReview(completed: false, carryOver: false);

    /// <summary>Unbinds the task of the current pomodoro, discarding a pending review. The task stays pending.</summary>
    public bool UnassignTask()
    {
        bool changed = _board.ClearActive();
        ClearReview();
        return changed;
    }

    /// <summary>Closes the review without deciding; the task keeps its binding and its pomodoro count.</summary>
    public void DismissReview() => ClearReview();

    private void ClearReview()
    {
        bool hadReview;
        lock (_gate)
        {
            hadReview = _pendingReview is not null;
            _pendingReview = null;
        }

        if (hadReview) ReviewResolved?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingReview = null;
        }

        _timer.Transitioned -= OnTransitioned;
    }

    /// <summary>
    /// Counts the pomodoro and raises the review when a focus ends naturally. A skipped focus is ignored: the user
    /// cancelled the phase, so no pomodoro was really spent on the task.
    /// </summary>
    private void OnTransitioned(PomodoroTransition transition)
    {
        if (transition.Ended != PomodoroPhase.Focus || transition.Skipped) return;
        if (_board.Active is not { } active) return;

        _board.RecordPomodoro(active.Id);
        FocusTask task = _board.Find(active.Id) ?? active;
        var review = new FocusTaskReview(task, transition.Cycle, transition.TotalCycles);
        lock (_gate)
        {
            if (_disposed) return;
            _pendingReview = review;
        }

        ReviewRequested?.Invoke(review);
    }
}
