using Island.Windows.Pomodoro;

namespace Island.Windows.Tests;

public class PomodoroFreeFocusStoreTests
{
    [Fact]
    public void Sums_sessions_by_day_and_profile_without_double_counting()
    {
        string path = Path.Combine(Path.GetTempPath(), $"free-focus-{Guid.NewGuid():N}.json");
        try
        {
            var store = new PomodoroFreeFocusStore(path);
            var today = new DateOnly(2026, 11, 15);
            Assert.True(store.Record("one", today, "study", TimeSpan.FromMinutes(30), out var total));
            Assert.Equal(TimeSpan.FromMinutes(30), total);
            Assert.True(store.Record("one", today, "study", TimeSpan.FromMinutes(30), out total));
            Assert.Equal(TimeSpan.FromMinutes(30), total);
            Assert.True(store.Record("two", today, "study", TimeSpan.FromMinutes(15), out total));
            Assert.Equal(TimeSpan.FromMinutes(45), total);
            Assert.True(store.Record("three", today, "work", TimeSpan.FromMinutes(10), out total));
            Assert.Equal(TimeSpan.FromMinutes(10), total);
        }
        finally { File.Delete(path); }
    }
}
