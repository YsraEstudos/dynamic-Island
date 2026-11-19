using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;
using Island.Core.Tasks;

namespace Island.Core.Tests.Tasks;

public sealed class PomodoroTaskLinkTests
{
    private static readonly DateTimeOffset Start0 = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IDisposable
    {
        public ManualScheduler Scheduler { get; } = new();
        public InMemoryFocusTaskStore Store { get; } = new();
        public FocusTaskBoard Board { get; }
        public PomodoroTimer Timer { get; }
        public PomodoroTaskLink Link { get; }
        public List<FocusTaskReview> Reviews { get; } = new();
        public List<FocusTask> Completed { get; } = new();

        public Rig(int focusMinutes = 1)
        {
            Board = new FocusTaskBoard(Store, () => Start0);
            IslandSettings settings = new()
            {
                PomodoroFocusMinutes = focusMinutes,
                PomodoroBreakMinutes = 1,
                PomodoroAutoAdvance = true,
            };
            Timer = new PomodoroTimer(Scheduler, () => settings, () => Start0 + Scheduler.Now);
            Link = new PomodoroTaskLink(Timer, Board);
            Link.ReviewRequested += review => Reviews.Add(review);
            Link.TaskCompleted += task => Completed.Add(task);
        }

        public void Advance(TimeSpan by) => Scheduler.Advance(by);

        public void Dispose()
        {
            Link.Dispose();
            Timer.Dispose();
        }
    }

    [Fact]
    public void A_focus_that_ends_with_a_bound_task_counts_the_pomodoro_and_asks_for_a_review()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Escrever relatório");
        rig.Link.Assign(task.Id);

        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        FocusTaskReview review = Assert.Single(rig.Reviews);
        Assert.Equal(task.Id, review.Task.Id);
        Assert.Equal(1, review.Cycle);
        Assert.Equal(1, review.TotalCycles);
        Assert.Equal(1, review.Task.PomodorosSpent);
        Assert.Equal(review.Task.Id, rig.Link.PendingReview!.Task.Id);
        Assert.Equal(1, rig.Board.Find(task.Id)!.PomodorosSpent);
    }

    [Fact]
    public void A_task_can_be_bound_while_the_focus_is_already_running()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Revisar prova");
        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromSeconds(20));

        Assert.True(rig.Link.Assign(task.Id));
        rig.Advance(TimeSpan.FromSeconds(40));

        Assert.Equal(1, rig.Board.Find(task.Id)!.PomodorosSpent);
        Assert.Single(rig.Reviews);
    }

    [Fact]
    public void A_break_that_ends_does_not_count_or_ask_again()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Ler artigo");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(1);

        rig.Advance(TimeSpan.FromMinutes(1));   // focus ends
        rig.Advance(TimeSpan.FromMinutes(1));   // break ends and finishes the plan

        Assert.Single(rig.Reviews);
        Assert.Equal(1, rig.Board.Find(task.Id)!.PomodorosSpent);
        Assert.True(rig.Board.Find(task.Id)!.IsCompleted is false);
    }

    [Fact]
    public void A_skipped_focus_is_not_counted_and_does_not_ask()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Assunto interrompido");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(2);
        rig.Advance(TimeSpan.FromSeconds(10));

        Assert.True(rig.Timer.SkipPhase());

        Assert.Empty(rig.Reviews);
        Assert.Equal(0, rig.Board.Find(task.Id)!.PomodorosSpent);
        Assert.Equal(task.Id, rig.Link.ActiveTask!.Id);
    }

    [Fact]
    public void Without_a_bound_task_nothing_is_raised()
    {
        using var rig = new Rig();

        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.Empty(rig.Reviews);
        Assert.Null(rig.Link.PendingReview);
    }

    [Fact]
    public void Answering_yes_completes_the_task_and_unbinds_it()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Terminar slides");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.True(rig.Link.MarkReviewCompleted());

        Assert.True(rig.Board.Find(task.Id)!.IsCompleted);
        Assert.Null(rig.Board.ActiveTaskId);
        Assert.Null(rig.Link.PendingReview);
        Assert.Single(rig.Completed);
        Assert.Empty(rig.Board.Pending);
    }

    [Fact]
    public void Answering_no_and_keeping_it_carries_the_task_to_the_next_pomodoro()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Estudar capítulo 4");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(2);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.True(rig.Link.KeepForNextPomodoro());

        Assert.False(rig.Board.Find(task.Id)!.IsCompleted);
        Assert.Equal(task.Id, rig.Link.ActiveTask!.Id);
        Assert.Null(rig.Link.PendingReview);

        // The next focus of the plan is the one that carries it, so it counts again.
        rig.Advance(TimeSpan.FromMinutes(1));   // break ends (manual? auto) - focus of cycle 2 starts
        rig.Advance(TimeSpan.FromMinutes(1));   // focus of cycle 2 ends

        Assert.Equal(2, rig.Board.Find(task.Id)!.PomodorosSpent);
        Assert.Equal(2, rig.Reviews.Count);
        Assert.Equal(task.Id, rig.Reviews[^1].Task.Id);
        Assert.Equal(2, rig.Reviews[^1].Cycle);
    }

    [Fact]
    public void Answering_no_and_releasing_keeps_the_task_pending_but_unbound()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Planejar viagem");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.True(rig.Link.ReleaseReview());

        Assert.False(rig.Board.Find(task.Id)!.IsCompleted);
        Assert.Null(rig.Link.ActiveTask);
        Assert.Single(rig.Board.Pending);
        Assert.Null(rig.Link.PendingReview);
    }

    [Fact]
    public void Dismissing_the_review_keeps_the_binding_and_the_count()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Ler e-mail");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        rig.Link.DismissReview();

        Assert.Null(rig.Link.PendingReview);
        Assert.Equal(task.Id, rig.Link.ActiveTask!.Id);
        Assert.Equal(1, rig.Board.Find(task.Id)!.PomodorosSpent);
    }

    [Fact]
    public void Unassigning_clears_the_binding_and_a_pending_review()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Ler e-mail");
        rig.Link.Assign(task.Id);
        rig.Timer.StartPlan(1);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull(rig.Link.PendingReview);
        Assert.True(rig.Link.UnassignTask());

        Assert.Null(rig.Link.PendingReview);
        Assert.Null(rig.Link.ActiveTask);
        Assert.False(rig.Board.Find(task.Id)!.IsCompleted);
        Assert.Single(rig.Board.Pending);
    }

    [Fact]
    public void Binding_another_task_discards_a_pending_review()
    {
        using var rig = new Rig();
        FocusTask first = rig.Board.Add("Primeira");
        FocusTask second = rig.Board.Add("Segunda");
        rig.Link.Assign(first.Id);
        rig.Timer.StartPlan(2);
        rig.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull(rig.Link.PendingReview);
        rig.Advance(TimeSpan.FromMinutes(1)); // break ends, focus 2 starts
        rig.Link.Assign(second.Id);

        Assert.Null(rig.Link.PendingReview);
        Assert.Equal(second.Id, rig.Link.ActiveTask!.Id);
        Assert.False(rig.Board.Find(first.Id)!.IsCompleted);
    }

    [Fact]
    public void Free_focus_is_not_counted_because_it_has_no_phase_transition()
    {
        using var rig = new Rig();
        FocusTask task = rig.Board.Add("Bloco livre");
        rig.Link.Assign(task.Id);

        rig.Timer.StartFreeFocus();
        rig.Advance(TimeSpan.FromMinutes(30));
        rig.Timer.Pause();

        Assert.Equal(0, rig.Board.Find(task.Id)!.PomodorosSpent);
        Assert.Empty(rig.Reviews);
    }
}
