using Island.Core.Tasks;
using Island.Windows.Tasks;

namespace Island.Windows.Tests.Tasks;

public sealed class JsonFocusTaskStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 9, 30, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "island-focus-tasks-" + Guid.NewGuid().ToString("N"));

    private string PathToFile => Path.Combine(_directory, JsonFocusTaskStore.FileName);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Round_trip_preserves_tasks_and_the_bound_task()
    {
        Guid bound = Guid.NewGuid();
        var data = new FocusTaskData
        {
            Tasks =
            [
                new FocusTask(bound, "Escrever relatório", Now, PlannedPomodoros: 3, PomodorosSpent: 2),
                new FocusTask(Guid.NewGuid(), "Feita", Now, CompletedAt: Now.AddHours(1)),
            ],
            ActiveTaskId = bound,
        };
        var store = new JsonFocusTaskStore(_directory);

        store.Save(data);
        FocusTaskData loaded = store.Load();

        Assert.Equal(data.Tasks, loaded.Tasks);
        Assert.Equal(bound, loaded.ActiveTaskId);
        Assert.True(loaded.Tasks.Single(task => task.Title == "Feita").IsCompleted);
        Assert.Equal(1, loaded.Tasks.Single(task => task.Title == "Feita").PomodorosLeft);
    }

    [Fact]
    public void A_missing_file_loads_an_empty_board()
    {
        Assert.Equal(FocusTaskData.Empty, new JsonFocusTaskStore(_directory).Load());
    }

    [Fact]
    public void A_corrupt_file_is_quarantined_instead_of_being_overwritten()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToFile, "{ broken");

        Assert.Equal(FocusTaskData.Empty, new JsonFocusTaskStore(_directory).Load());

        Assert.False(File.Exists(PathToFile));
        string recovery = Assert.Single(Directory.GetFiles(_directory, JsonFocusTaskStore.FileName + ".bad*"));
        Assert.Equal("{ broken", File.ReadAllText(recovery));
    }

    [Fact]
    public void Saving_again_replaces_the_file_without_leaving_temporaries()
    {
        var store = new JsonFocusTaskStore(_directory);
        store.Save(new FocusTaskData { Tasks = [new FocusTask(Guid.NewGuid(), "Primeira", Now)] });
        store.Save(new FocusTaskData { Tasks = [new FocusTask(Guid.NewGuid(), "Segunda", Now)] });

        Assert.Equal("Segunda", Assert.Single(store.Load().Tasks).Title);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Unknown_properties_and_trailing_commas_are_tolerated()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToFile, """
        {
          "tasks": [
            { "id": "3f2504e0-4f89-11d3-9a0c-0305e82c3301", "title": "Manual", "createdAt": "2026-11-18T09:30:00+00:00", }
          ],
          "futureField": 42,
        }
        """);

        FocusTask task = Assert.Single(new JsonFocusTaskStore(_directory).Load().Tasks);
        Assert.Equal("Manual", task.Title);
        Assert.Equal(1, task.PlannedPomodoros);
    }
}
