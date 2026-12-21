using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.Windows.Tests;

public sealed class AngryLiveStateWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "island-angry-writer-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Concurrent_flushes_are_serialized()
    {
        var settings = new IslandSettings();
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => settings);
        using var angry = new AngryPomodoro(timer, () => "test phrase");
        var store = new AngryLiveStateStore(Path.Combine(_dir, "angry-live.json"));
        int active = 0, maxActive = 0;
        object gate = new();
        DateTimeOffset Clock()
        {
            lock (gate)
            {
                active++;
                maxActive = Math.Max(maxActive, active);
            }
            Thread.Sleep(40);
            lock (gate) active--;
            return DateTimeOffset.UtcNow;
        }

        using var writer = new AngryLiveStateWriter(angry, timer, store, scheduler, clock: Clock);
        using var start = new ManualResetEventSlim(false);
        Task[] tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            start.Wait();
            writer.Flush();
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, maxActive);
        Assert.NotNull(store.Read());
    }
}
