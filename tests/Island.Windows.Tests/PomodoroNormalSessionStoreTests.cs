using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.Windows.Tests;

public class PomodoroNormalSessionStoreTests
{
    [Fact]
    public void Saves_and_restores_full_timer_state_without_consuming_it()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pomodoro-{Guid.NewGuid():N}.json");
        try
        {
            var store = new PomodoroNormalSessionStore(path);
            var state = new PomodoroTimerState(PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(12), true,
                5, 2, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(5), true, "Estudo", false, 4, TimeSpan.FromMinutes(15));
            Assert.True(store.Save(state));
            Assert.Equal(state, store.Load());
            Assert.Equal(state, store.Load());
            store.Clear();
            Assert.Null(store.Load());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Unreadable_snapshot_is_not_overwritten()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pomodoro-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{corrupt");
            var store = new PomodoroNormalSessionStore(path);
            var state = new PomodoroTimerState(PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(12), true,
                1, 1, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(5), true, "", false);
            Assert.False(store.Save(state));
            Assert.Equal("{corrupt", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Unreadable_snapshot_loaded_as_null_is_not_overwritten()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pomodoro-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{corrupt");
            var store = new PomodoroNormalSessionStore(path);
            Assert.Null(store.Load());
            var state = new PomodoroTimerState(PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(12), true,
                1, 1, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(5), true, "", false);
            Assert.False(store.Save(state));
            Assert.Equal("{corrupt", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Save_after_validation_does_not_reread_the_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pomodoro-{Guid.NewGuid():N}.json");
        try
        {
            var store = new PomodoroNormalSessionStore(path);
            var state = new PomodoroTimerState(PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(12), true,
                1, 1, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(5), true, "", false);
            Assert.True(store.Save(state));
            Assert.NotNull(store.Load());

            // Replace the content by garbage of the same length and timestamp: a Save that re-read (and parsed)
            // the file would refuse it, while the cached validity lets the store overwrite without parsing.
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            long length = new FileInfo(path).Length;
            File.WriteAllText(path, new string('x', (int)length));
            File.SetLastWriteTimeUtc(path, stamp);

            var next = state with { Remaining = TimeSpan.FromMinutes(10) };
            Assert.True(store.Save(next));
            Assert.Equal(next, store.Load());
        }
        finally { File.Delete(path); }
    }
}
