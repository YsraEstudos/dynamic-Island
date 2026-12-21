using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.Windows.Tests;

[Collection("Calendar WPF")]
public class PomodoroContinuityTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Idle_pause_respects_angry_lock(bool angryMode, bool expectedPaused)
    {
        WpfStaTestHost.Run(_ =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"continuity-{Guid.NewGuid():N}.json");
            try
            {
                var clock = new ManualScheduler();
                var settings = new IslandSettings { PomodoroIdlePauseEnabled = true, PomodoroIdleMinutes = 5 };
                using var timer = new PomodoroTimer(clock, () => settings, () => DateTimeOffset.UnixEpoch + clock.Now);
                using var angry = new AngryPomodoro(timer);
                var type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroContinuity")!;
                using var continuity = (IDisposable)Activator.CreateInstance(type, timer, angry, (Func<IslandSettings>)(() => settings),
                    new PomodoroNormalSessionStore(path), (Action<string>)(message => { }))!;
                type.GetProperty("IdleTimeProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(continuity, (Func<TimeSpan>)(() => TimeSpan.FromMinutes(6)));
                if (angryMode) angry.Engage(1); else timer.StartPlan(1);
                type.GetMethod("OnPoll", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(continuity, [null, EventArgs.Empty]);
                Assert.Equal(!expectedPaused, timer.IsRunning);
                Assert.Equal(angryMode, timer.ControlsLocked);
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void Inactive_timer_does_not_arm_checkpoints_or_query_windows_idle_time()
    {
        WpfStaTestHost.Run(_ =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"continuity-{Guid.NewGuid():N}.json");
            var clock = new ManualScheduler();
            var settings = new IslandSettings { PomodoroIdlePauseEnabled = true };
            using var timer = new PomodoroTimer(clock, () => settings);
            using var angry = new AngryPomodoro(timer);
            var type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroContinuity")!;
            using var continuity = (IDisposable)Activator.CreateInstance(type, timer, angry, (Func<IslandSettings>)(() => settings),
                new PomodoroNormalSessionStore(path), (Action<string>)(_ => { }))!;
            var idleReads = 0;
            type.GetProperty("IdleTimeProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(continuity, (Func<TimeSpan>)(() => { idleReads++; return TimeSpan.FromMinutes(10); }));
            var owner = new System.Windows.Window();
            try
            {
                type.GetMethod("Start")!.Invoke(continuity, [owner]);
                type.GetMethod("OnPoll", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(continuity, [null, EventArgs.Empty]);

                var poll = (System.Windows.Threading.DispatcherTimer)type.GetField("_poll",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(continuity)!;
                Assert.False(poll.IsEnabled);
                Assert.Equal(0, idleReads);
                Assert.False(File.Exists(path));
            }
            finally { owner.Close(); }
        });
    }

    [Fact]
    public void An_unchanged_paused_snapshot_is_not_replaced_on_later_checks()
    {
        WpfStaTestHost.Run(_ =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"continuity-{Guid.NewGuid():N}.json");
            try
            {
                var clock = new ManualScheduler();
                using var timer = new PomodoroTimer(clock, () => new IslandSettings());
                using var angry = new AngryPomodoro(timer);
                var type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroContinuity")!;
                using var continuity = (IDisposable)Activator.CreateInstance(type, timer, angry, (Func<IslandSettings>)(() => new()),
                    new PomodoroNormalSessionStore(path), (Action<string>)(_ => { }))!;
                var tick = type.GetMethod("OnPoll", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                timer.StartPlan(2);
                timer.Pause();
                tick.Invoke(continuity, [null, EventArgs.Empty]);
                WaitForSaves(continuity);
                Assert.True(File.Exists(path));

                DateTime stamp = new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(path, stamp);
                tick.Invoke(continuity, [null, EventArgs.Empty]);
                WaitForSaves(continuity);
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void Starting_and_pausing_focus_rearms_then_stops_the_checkpoint()
    {
        WpfStaTestHost.Run(_ =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"continuity-{Guid.NewGuid():N}.json");
            try
            {
                var clock = new ManualScheduler();
                using var timer = new PomodoroTimer(clock, () => new IslandSettings());
                using var angry = new AngryPomodoro(timer);
                var type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroContinuity")!;
                var store = new PomodoroNormalSessionStore(path);
                using var continuity = (IDisposable)Activator.CreateInstance(type, timer, angry, (Func<IslandSettings>)(() => new()),
                    store, (Action<string>)(_ => { }))!;
                var poll = (System.Windows.Threading.DispatcherTimer)type.GetField("_poll",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(continuity)!;
                var owner = new System.Windows.Window();
                try
                {
                    type.GetMethod("Start")!.Invoke(continuity, [owner]);
                    timer.StartPlan(2);
                    poll.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    WaitForSaves(continuity);
                    Assert.True(poll.IsEnabled);
                    Assert.True(store.Load()!.Running);

                    timer.Pause();
                    poll.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    WaitForSaves(continuity);
                    Assert.False(poll.IsEnabled);
                    Assert.False(store.Load()!.Running);
                }
                finally { owner.Close(); }
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void Suspension_pauses_normal_focus_and_restores_a_paused_snapshot()
    {
        WpfStaTestHost.Run(_ =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"continuity-{Guid.NewGuid():N}.json");
            try
            {
                var clock = new ManualScheduler();
                using var timer = new PomodoroTimer(clock, () => new IslandSettings(), () => DateTimeOffset.UnixEpoch + clock.Now);
                using var angry = new AngryPomodoro(timer);
                var notices = new List<string>();
                var type = typeof(Island.App.App).Assembly.GetType("Island.App.Shell.PomodoroContinuity")!;
                var store = new PomodoroNormalSessionStore(path);
                using var continuity = (IDisposable)Activator.CreateInstance(type, timer, angry, (Func<IslandSettings>)(() => new()), store, (Action<string>)notices.Add)!;
                timer.StartPlan(2);
                clock.Advance(TimeSpan.FromMinutes(3));
                type.GetMethod("Suspend")!.Invoke(continuity, null);
                clock.Advance(TimeSpan.FromMinutes(60));
                type.GetMethod("Resume")!.Invoke(continuity, null);
                Assert.False(timer.IsRunning);
                Assert.Equal(TimeSpan.FromMinutes(22), timer.Remaining);
                Assert.False(store.Load()!.Running);
                Assert.Single(notices);
            }
            finally { File.Delete(path); }
        });
    }

    private static void WaitForSaves(object continuity)
    {
        var method = continuity.GetType().GetMethod("WaitForPendingSaves",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        Assert.True((bool)method.Invoke(continuity, [TimeSpan.FromSeconds(5)])!);
    }
}
