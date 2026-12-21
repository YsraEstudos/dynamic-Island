using Island.App.Shell;
using Island.Core.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Island.Windows.Tests;

public sealed class FullscreenRecheckSchedulerTests
{
    private sealed class ManualTimer : IFullscreenRecheckTimer
    {
        public List<(TimeSpan Delay, Action Callback)> Scheduled { get; } = [];
        public bool Disposed { get; private set; }

        public void Schedule(TimeSpan delay, Action callback)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Scheduled.Add((delay, callback));
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Schedule_UsesDebounceDelay_AndEvaluates()
    {
        var timer = new ManualTimer();
        int evaluations = 0;
        bool? applied = null;
        using var scheduler = new FullscreenRecheckScheduler(() => { evaluations++; return true; }, value => applied = value, timer);

        scheduler.Schedule();
        var (delay, callback) = Assert.Single(timer.Scheduled);
        Assert.Equal(FullscreenRecheckScheduler.DefaultDelay, delay);
        Assert.Equal(0, evaluations);

        callback();
        Assert.Equal(1, evaluations);
        Assert.True(applied);
    }

    [Fact]
    public void Burst_OnlyRunsTheLatestScheduledCallback()
    {
        var timer = new ManualTimer();
        int evaluations = 0;
        using var scheduler = new FullscreenRecheckScheduler(() => { evaluations++; return false; }, _ => { }, timer);

        scheduler.Schedule();
        Action first = timer.Scheduled[0].Callback;
        scheduler.Schedule();
        Action second = timer.Scheduled[1].Callback;

        first();    // superseded by the later notification
        Assert.Equal(0, evaluations);

        second();
        Assert.Equal(1, evaluations);

        second();   // a repeated delivery of an already handled callback is ignored
        Assert.Equal(1, evaluations);
    }

    [Fact]
    public void EvaluateFailure_IsLoggedAndDoesNotThrow()
    {
        var timer = new ManualTimer();
        int applied = 0;
        using var scheduler = new FullscreenRecheckScheduler(
            () => throw new InvalidOperationException("foreground lookup failed"),
            _ => applied++,
            timer,
            NullLogger.Instance);

        scheduler.Schedule();
        Exception? error = Record.Exception(timer.Scheduled[0].Callback);

        Assert.Null(error);
        Assert.Equal(0, applied);
    }

    [Fact]
    public void Dispose_PreventsPendingCallback()
    {
        var timer = new ManualTimer();
        int evaluations = 0;
        var scheduler = new FullscreenRecheckScheduler(() => { evaluations++; return true; }, _ => { }, timer);

        scheduler.Schedule();
        Action callback = timer.Scheduled[0].Callback;
        scheduler.Dispose();

        Assert.True(timer.Disposed);
        callback();
        Assert.Equal(0, evaluations);
        scheduler.Schedule();
        Assert.Single(timer.Scheduled);
    }

    [Fact]
    public void FakeDisplayService_Evaluate_ReturnsConfiguredState()
    {
        var display = new FakeDisplayService();
        display.SetFullscreen(true, isGame: true);

        Assert.True(display.Evaluate());
        Assert.Equal(1, display.EvaluateCount);
        Assert.True(display.IsFullscreenAppActive);
        Assert.True(display.IsGameFullscreenActive);
    }

    [Fact]
    public void Scheduler_WithFakeDisplay_AppliesLatestState()
    {
        var display = new FakeDisplayService();
        display.SetFullscreen(true, isGame: true);
        var timer = new ManualTimer();
        bool? applied = null;
        using var scheduler = new FullscreenRecheckScheduler(display.Evaluate, value => applied = value, timer);

        scheduler.Schedule();
        timer.Scheduled[^1].Callback();

        Assert.Equal(1, display.EvaluateCount);
        Assert.True(applied);
    }
}
