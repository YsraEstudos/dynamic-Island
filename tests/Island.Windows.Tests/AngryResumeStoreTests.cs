using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.Windows.Tests;

public sealed class AngryResumeStoreTests : IDisposable
{
    private static readonly DateTimeOffset SavedAt = new(2026, 10, 27, 10, 1, 0, TimeSpan.FromHours(-3));
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"angry-resume-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(_path) + "*"))
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static AngryResumeState Sample() => new(
        new PomodoroTimerState(PomodoroPhase.Focus, TimeSpan.FromMinutes(25), TimeSpan.FromSeconds(40), true, 4, 2,
            TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(5), true, "Revisar matemática", false),
        Locked: true, Phrase: "Eu desisto do meu foco agora, e sei disso.", Scheduled: false);

    [Fact]
    public void A_saved_session_is_taken_once_and_comes_back_unchanged()
    {
        var store = new JsonAngryResumeStore(_path);
        Assert.True(store.TrySave(Sample(), SavedAt));

        Assert.Equal(Sample(), store.Take(SavedAt.AddSeconds(30), MaxAge));
        Assert.Null(store.Take(SavedAt.AddSeconds(30), MaxAge));
    }

    [Fact]
    public void A_session_saved_too_long_ago_is_dropped()
    {
        var store = new JsonAngryResumeStore(_path);
        Assert.True(store.TrySave(Sample(), SavedAt));

        Assert.Null(store.Take(SavedAt + MaxAge + TimeSpan.FromSeconds(1), MaxAge));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void A_corrupt_file_is_quarantined_without_throwing()
    {
        File.WriteAllText(_path, "{ not json");

        Assert.Null(new JsonAngryResumeStore(_path).Take(SavedAt, MaxAge));
        Assert.False(File.Exists(_path));
        Assert.Equal("{ not json", File.ReadAllText(_path + ".bad"));
    }

    [Fact]
    public void An_inconsistent_session_is_rejected_and_preserved_as_bad()
    {
        var store = new JsonAngryResumeStore(_path);
        AngryResumeState inconsistent = Sample() with
        {
            // More cycles than the plan has: impossible state, must not be restored into the timer controls.
            Timer = Sample().Timer with { PlanCycle = 5, PlanTotal = 4 },
        };
        Assert.True(store.TrySave(inconsistent, SavedAt));

        Assert.Null(store.Take(SavedAt.AddSeconds(5), MaxAge));
        Assert.False(File.Exists(_path));
        Assert.True(File.Exists(_path + ".bad"));
    }

    [Fact]
    public void A_session_saved_in_the_future_is_restored_instead_of_dropped()
    {
        var store = new JsonAngryResumeStore(_path);
        Assert.True(store.TrySave(Sample(), SavedAt));

        // The clock moved backwards between the save and the restart (age < 0): restore the session.
        Assert.Equal(Sample(), store.Take(SavedAt.AddMinutes(-2), MaxAge));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Nothing_is_taken_when_no_session_was_saved()
    {
        Assert.Null(new JsonAngryResumeStore(_path).Take(SavedAt, MaxAge));
    }
}
