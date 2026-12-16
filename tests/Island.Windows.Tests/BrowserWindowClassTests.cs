using Island.Core.Pomodoro;
using Island.Windows.Configuration;
using Island.Windows.Focus;

namespace Island.Windows.Tests;

/// <summary>
/// The site guard only minimizes standalone browsers. Electron/WebView2/Steam windows share Chrome_WidgetWin_1
/// with Chromium browsers, but they are not browsers: a title that mentions Reddit or YouTube must not close them.
/// </summary>
public sealed class BrowserWindowClassTests
{
    [Theory]
    [InlineData("chrome", true)]
    [InlineData("MSEDGE.EXE", true)]
    [InlineData("firefox", true)]
    [InlineData("brave", true)]
    [InlineData("opera_gx", true)]
    [InlineData("vivaldi", true)]
    [InlineData("meubrowser", false)]       // no longer guessed from the window class
    [InlineData("msedgewebview2", false)]
    [InlineData("steamwebhelper", false)]
    [InlineData("electron", false)]
    [InlineData("OpenCode", false)]
    [InlineData("Code", false)]
    [InlineData("Discord", false)]
    [InlineData("notepad", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_standalone_browsers_are_recognized(string? processName, bool expected)
    {
        Assert.Equal(expected, BlockedSites.IsBrowserProcess(processName));
        Assert.Equal(expected, BlockedSites.IsBrowserWindow(processName));
    }

    [Fact]
    public void Electron_webview_and_steam_apps_are_never_blocked_even_when_the_title_mentions_reddit()
    {
        foreach (var process in new[] { "OpenCode", "Code", "Discord", "msedgewebview2", "steamwebhelper", "electron", "notepad", "meubrowser" })
        {
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "reddit.com/r/brasil - Reddit", SiteGuardMode.All, out _), process);
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "reddit.com/r/brasil - Reddit", "Reddit - Dive into anything", SiteGuardMode.All, out _), process);
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "Lo-fi - YouTube", SiteGuardMode.BreakRelease, out _), process);
        }
    }

    [Fact]
    public void Browsers_with_blocked_words_in_the_title_are_still_minimized()
    {
        Assert.True(ForegroundSiteGuard.ShouldBlock("chrome", "r/brasil - Reddit - Google Chrome", SiteGuardMode.All, out string? site));
        Assert.Equal("Reddit", site);

        Assert.True(ForegroundSiteGuard.ShouldBlock("msedge", "Home / X - Microsoft Edge", SiteGuardMode.All, out site));
        Assert.Equal("Twitter/X", site);

        Assert.False(ForegroundSiteGuard.ShouldBlock("chrome", "Gmail - Inbox", SiteGuardMode.All, out _));
    }

    [Fact]
    public void The_break_release_mode_applies_to_browsers()
    {
        Assert.False(ForegroundSiteGuard.ShouldBlock("chrome", "Instagram", SiteGuardMode.BreakRelease, out _));
        Assert.True(ForegroundSiteGuard.ShouldBlock("chrome", "Instagram", SiteGuardMode.All, out _));
        Assert.True(ForegroundSiteGuard.ShouldBlock("firefox", "XVideos", SiteGuardMode.BreakRelease, out _));
    }

    [Fact]
    public void The_guard_is_off_when_the_mode_is_off()
    {
        Assert.False(ForegroundSiteGuard.ShouldBlock("chrome", "YouTube", SiteGuardMode.Off, out _));
    }
}
public sealed class SettingsTamperWatchTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"settings-watch-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { if (File.Exists(_path)) File.Delete(_path); }
        catch (IOException) { }
    }

    [Fact]
    public async Task An_external_edit_is_reported()
    {
        File.WriteAllText(_path, "{\"phoneBlockEnabled\":true}");
        using var watch = new SettingsTamperWatch(_path, TimeSpan.FromMilliseconds(40));
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        watch.ChangedExternally += () => changed.TrySetResult(true);
        watch.Start();

        File.WriteAllText(_path, "{\"phoneBlockEnabled\":false}");

        Assert.True(await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(5))) == changed.Task);
    }

    [Fact]
    public async Task The_apps_own_save_is_not_reported_as_tampering()
    {
        File.WriteAllText(_path, "{}");
        using var watch = new SettingsTamperWatch(_path, TimeSpan.FromMilliseconds(40));
        int changes = 0;
        watch.ChangedExternally += () => Interlocked.Increment(ref changes);
        watch.Start();

        File.WriteAllText(_path, "{\"phoneBlockEnabled\":true}");
        watch.NoteApplicationSave();
        await Task.Delay(300);

        Assert.Equal(0, changes);
    }

    [Fact]
    public void Starting_after_the_file_disappeared_reports_the_removal()
    {
        using var watch = new SettingsTamperWatch(_path, TimeSpan.FromMilliseconds(40));
        int changes = 0;
        watch.ChangedExternally += () => Interlocked.Increment(ref changes);
        File.WriteAllText(_path, "{}");
        watch.Start();

        File.Delete(_path);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref changes) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(20);

        Assert.True(Volatile.Read(ref changes) > 0);
    }
}
