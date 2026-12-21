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

    [Fact]
    public async Task ConcurrentFlush_OlderSnapshotCannotOverwriteNewer()
    {
        var settings = new IslandSettings();
        var scheduler = new ManualScheduler();
        using var timer = new PomodoroTimer(scheduler, () => settings);
        using var angry = new AngryPomodoro(timer, () => "test phrase");
        var store = new AngryLiveStateStore(Path.Combine(_dir, "angry-live.json"));
        angry.Engage(1);
        Assert.True(angry.IsSessionActive);

        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        int clockCalls = 0;
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset Clock()
        {
            int call = Interlocked.Increment(ref clockCalls);
            if (call == 1)
            {
                firstEntered.Set();
                Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(10)));
            }
            return t0.AddSeconds(call);
        }

        using var writer = new AngryLiveStateWriter(angry, timer, store, scheduler, clock: Clock);
        Task older = Task.Run(() => writer.Flush());
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(10)));

        // The session ends while the first flush is held before writing its snapshot; a newer flush starts.
        angry.NewPhrase();
        Assert.True(angry.TryUnlock("test phrase"));
        using var newerStarted = new ManualResetEventSlim(false);
        Task newer = Task.Run(() =>
        {
            newerStarted.Set();
            writer.Flush();
        });
        Assert.True(newerStarted.Wait(TimeSpan.FromSeconds(10)));
        await Task.Delay(100);
        int callsBeforeRelease = Volatile.Read(ref clockCalls);

        releaseFirst.Set();
        await Task.WhenAll(older, newer);

        // The gate kept the newer flush from even capturing its clock while the older one was in flight.
        Assert.Equal(1, callsBeforeRelease);
        AngryLiveState? final = store.Read();
        Assert.NotNull(final);
        Assert.False(final.Active);
        Assert.Equal(t0.AddSeconds(2), final.SavedAtUtc);
    }
}
