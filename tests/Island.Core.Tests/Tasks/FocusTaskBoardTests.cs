using Island.Core.Fakes;
using Island.Core.Tasks;

namespace Island.Core.Tests.Tasks;

public sealed class FocusTaskBoardTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class ThrowingStore : IFocusTaskStore
    {
        public FocusTaskData Load() => throw new IOException("unreadable");

        public void Save(FocusTaskData data) => throw new InvalidOperationException("must not write");
    }

    private static FocusTaskBoard Board(InMemoryFocusTaskStore? store = null) =>
        new(store ?? new InMemoryFocusTaskStore(), () => Now);

    [Fact]
    public void Add_trims_the_title_and_clamps_the_planned_pomodoros()
    {
        var store = new InMemoryFocusTaskStore();
        FocusTaskBoard board = Board(store);

        FocusTask lower = board.Add("  Revisar cálculo  ", plannedPomodoros: 0);
        FocusTask upper = board.Add("Ler capítulo", plannedPomodoros: 99);

        Assert.Equal("Revisar cálculo", lower.Title);
        Assert.Equal(FocusTaskBoard.MinPlannedPomodoros, lower.PlannedPomodoros);
        Assert.Equal(FocusTaskBoard.MaxPlannedPomodoros, upper.PlannedPomodoros);
        Assert.False(lower.IsCompleted);
        Assert.Equal(Now, lower.CreatedAt);
        Assert.Equal(2, store.Saved.Tasks.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Add_rejects_a_blank_title(string title)
    {
        Assert.Throws<ArgumentException>(() => Board().Add(title));
    }

    [Fact]
    public void Add_limits_the_title_length()
    {
        FocusTask task = Board().Add(new string('a', FocusTaskBoard.MaxTitleLength + 40));

        Assert.Equal(FocusTaskBoard.MaxTitleLength, task.Title.Length);
    }

    [Fact]
    public void Assign_binds_a_pending_task_and_replaces_the_previous_binding()
    {
        var store = new InMemoryFocusTaskStore();
        FocusTaskBoard board = Board(store);
        FocusTask first = board.Add("Primeira");
        FocusTask second = board.Add("Segunda");

        Assert.True(board.Assign(first.Id));
        Assert.Equal(first.Id, board.ActiveTaskId);
        Assert.Equal(first.Id, board.Active!.Id);

        Assert.True(board.Assign(second.Id));
        Assert.Equal(second.Id, store.Saved.ActiveTaskId);

        // The first task is still pending, just no longer bound.
        Assert.Equal(2, board.Pending.Count);
        Assert.False(board.Assign(second.Id)); // already bound: no change
    }

    [Fact]
    public void A_completed_task_cannot_be_bound()
    {
        FocusTaskBoard board = Board();
        FocusTask task = board.Add("Fechar relatório");
        board.Complete(task.Id);

        Assert.False(board.Assign(task.Id));
        Assert.Null(board.Active);
    }

    [Fact]
    public void Complete_marks_the_time_and_unbinds_the_task()
    {
        var store = new InMemoryFocusTaskStore();
        FocusTaskBoard board = Board(store);
        FocusTask task = board.Add("Fechar relatório");
        board.Assign(task.Id);

        Assert.True(board.Complete(task.Id));
        FocusTask completed = board.Find(task.Id)!;
        Assert.True(completed.IsCompleted);
        Assert.Equal(Now, completed.CompletedAt);
        Assert.Null(store.Saved.ActiveTaskId);
        Assert.Single(board.Completed);
        Assert.Empty(board.Pending);

        Assert.False(board.Complete(task.Id)); // already completed
    }

    [Fact]
    public void Reopen_returns_a_completed_task_to_the_pending_list()
    {
        FocusTaskBoard board = Board();
        FocusTask task = board.Add("Estudar limites");
        board.Complete(task.Id);

        Assert.True(board.Reopen(task.Id));
        Assert.False(board.Find(task.Id)!.IsCompleted);
        Assert.Single(board.Pending);
        Assert.Empty(board.Completed);
    }

    [Fact]
    public void RecordPomodoro_counts_only_pending_tasks()
    {
        var store = new InMemoryFocusTaskStore();
        FocusTaskBoard board = Board(store);
        FocusTask task = board.Add("Escrever resumo");

        Assert.True(board.RecordPomodoro(task.Id));
        Assert.True(board.RecordPomodoro(task.Id));
        Assert.Equal(2, board.Find(task.Id)!.PomodorosSpent);
        Assert.Equal(2, store.Saved.Tasks[0].PomodorosSpent);

        board.Complete(task.Id);
        Assert.False(board.RecordPomodoro(task.Id));
        Assert.Equal(2, board.Find(task.Id)!.PomodorosSpent);
    }

    [Fact]
    public void Delete_removes_the_task_and_clears_the_binding()
    {
        FocusTaskBoard board = Board();
        FocusTask task = board.Add("Descartar");
        board.Assign(task.Id);

        Assert.True(board.Delete(task.Id));
        Assert.Null(board.Find(task.Id));
        Assert.Null(board.ActiveTaskId);
        Assert.False(board.Delete(task.Id));
    }

    [Fact]
    public void Pending_puts_the_bound_task_first_and_completed_goes_last_first()
    {
        FocusTaskBoard board = Board();
        FocusTask oldest = board.Add("Antiga");
        FocusTask middle = board.Add("Média");
        FocusTask newest = board.Add("Nova");
        board.Assign(middle.Id);

        Assert.Equal(new[] { middle.Id, oldest.Id, newest.Id }, board.Pending.Select(task => task.Id));
    }

    [Fact]
    public void A_failed_save_keeps_the_change_in_memory_and_reports_it()
    {
        var store = new InMemoryFocusTaskStore { NextSaveFailure = new IOException("disk full") };
        FocusTaskBoard board = Board(store);

        FocusTask task = board.Add("Sem disco", 2);

        Assert.Equal("Sem disco", task.Title);
        Assert.Single(board.Pending);
        Assert.NotNull(board.SaveError);
        Assert.True(board.IsAvailable);

        // The next successful write clears the report.
        board.Assign(task.Id);
        Assert.Null(board.SaveError);
    }

    [Fact]
    public void An_unreadable_store_disables_writes_and_exposes_the_error()
    {
        var board = new FocusTaskBoard(new ThrowingStore(), () => Now);

        Assert.False(board.IsAvailable);
        Assert.NotNull(board.LoadError);
        Assert.Empty(board.Pending);
        Assert.Throws<IOException>(() => board.Add("Não pode salvar"));
    }

    [Fact]
    public void Loading_normalizes_dropped_duplicates_and_stale_bindings()
    {
        Guid duplicate = Guid.NewGuid();
        var store = new InMemoryFocusTaskStore(new FocusTaskData
        {
            Tasks = new[]
            {
                new FocusTask(duplicate, "  Válida  ", Now, PlannedPomodoros: 0, PomodorosSpent: -3),
                new FocusTask(duplicate, "Duplicada", Now),
                new FocusTask(Guid.Empty, "   ", Now),
                new FocusTask(Guid.NewGuid(), "Concluída", Now, CompletedAt: Now),
            },
            ActiveTaskId = duplicate,
        });

        FocusTaskBoard board = Board(store);

        Assert.Equal(3, board.Completed.Count + board.Pending.Count);
        Assert.Equal(new HashSet<string> { "Válida", "Duplicada" }, board.Pending.Select(task => task.Title).ToHashSet());
        Assert.Equal(FocusTaskBoard.MinPlannedPomodoros, board.Pending.Single(task => task.Title == "Válida").PlannedPomodoros);
        Assert.Equal(0, board.Pending.Single(task => task.Title == "Válida").PomodorosSpent);
        Assert.Equal(board.Pending.Single(task => task.Title == "Válida").Id, board.ActiveTaskId);
        Assert.NotEqual(Guid.Empty, board.Pending.Single(task => task.Title == "Duplicada").Id);
    }

    [Fact]
    public void A_stale_binding_to_a_completed_task_is_cleared_on_load()
    {
        Guid id = Guid.NewGuid();
        var store = new InMemoryFocusTaskStore(new FocusTaskData
        {
            Tasks = new[] { new FocusTask(id, "Feita", Now, CompletedAt: Now) },
            ActiveTaskId = id,
        });

        FocusTaskBoard board = Board(store);

        Assert.Null(board.ActiveTaskId);
        Assert.Empty(board.Pending);
        Assert.Single(board.Completed);
    }

    [Fact]
    public void Changed_is_raised_once_per_effective_change()
    {
        FocusTaskBoard board = Board();
        int changes = 0;
        board.Changed += () => changes++;

        FocusTask task = board.Add("Uma");
        board.Rename(task.Id, "Uma tarefa");
        board.Rename(task.Id, "Uma tarefa"); // nothing changed
        board.Assign(task.Id);
        board.Assign(task.Id); // nothing changed

        Assert.Equal(3, changes);
    }
}
