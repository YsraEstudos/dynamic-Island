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
}
