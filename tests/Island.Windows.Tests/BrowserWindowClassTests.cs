using Island.Core.Pomodoro;
using Island.Windows.Configuration;
using Island.Windows.Focus;

namespace Island.Windows.Tests;

/// <summary>
/// The site guard only minimizes standalone browsers. Electron/WebView2/Steam windows share Chrome_WidgetWin_1
/// with Chromium browsers, but they are not browsers: a title that mentions Reddit or YouTube must not close them.
/// Renamed portable browsers are still recovered: Gecko/IE by class, Chromium by executable brand metadata.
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
    [InlineData("meubrowser", false)]
    [InlineData("msedgewebview2", false)]
    [InlineData("steamwebhelper", false)]
    [InlineData("electron", false)]
    [InlineData("OpenCode", false)]
    [InlineData("Code", false)]
    [InlineData("Discord", false)]
    [InlineData("notepad", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_standalone_browser_processes_are_recognized_by_name(string? processName, bool expected)
    {
        Assert.Equal(expected, BlockedSites.IsBrowserProcess(processName));
        Assert.Equal(expected, BlockedSites.IsBrowserWindow(processName, windowClass: null));
    }

    [Fact]
    public void A_renamed_portable_gecko_or_ie_browser_is_caught_by_its_window_class()
    {
        // "ff.exe" / "meubrowser.exe" are not in the process allowlist; Gecko classes are not shared with Electron.
        Assert.True(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity("ff", "MozillaWindowClass")));
        Assert.True(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity("meubrowser", "MozillaWindowClass")));
        Assert.True(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity("oldie", "IEFrame")));

        var renamed = new BrowserWindowIdentity("ff", "MozillaWindowClass");
        Assert.True(ForegroundSiteGuard.ShouldBlock(renamed, "r/brasil - Reddit", null, SiteGuardMode.All, out string? site));
        Assert.Equal("Reddit", site);
        Assert.True(ForegroundSiteGuard.ShouldBlock(renamed, "XVideos - Perfil", null, SiteGuardMode.All, out site));
        Assert.Equal(BlockedSites.Default.Single(s => s.IsAdult).Name, site);

        // Thunderbird is a Gecko app but not a browser.
        Assert.False(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity("thunderbird", "MozillaWindowClass")));
    }

    [Theory]
    [InlineData("Google Chrome", "Google Chrome", "Google LLC")]
    [InlineData("Brave Browser", "Brave", "Brave Software")]
    [InlineData("Opera Internet Browser", "Opera", "Opera Software")]
    [InlineData("Vivaldi", "Vivaldi", "Vivaldi Technologies")]
    [InlineData("Microsoft Edge", "Microsoft Edge", "Microsoft Corporation")]
    [InlineData("Chromium", "Chromium", "The Chromium Authors")]
    public void A_renamed_chromium_browser_is_caught_by_its_executable_metadata(string description, string product, string company)
    {
        var renamed = new BrowserWindowIdentity("meubrowser", "Chrome_WidgetWin_1", description, product, company);
        Assert.True(BlockedSites.IsBrowserWindow(renamed));
        Assert.True(ForegroundSiteGuard.ShouldBlock(renamed, "reddit.com/r/brasil - Reddit", null, SiteGuardMode.All, out _));
    }

    [Fact]
    public void Chromium_class_without_browser_metadata_is_not_enough_for_a_named_process()
    {
        Assert.False(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity("meubrowser", "Chrome_WidgetWin_1")));
        Assert.False(BlockedSites.IsBrowserWindow(
            new BrowserWindowIdentity("OpenCode", "Chrome_WidgetWin_1", "OpenCode", "OpenCode", "OpenCode")));
        Assert.False(BlockedSites.IsBrowserWindow(
            new BrowserWindowIdentity("Discord", "Chrome_WidgetWin_1", "Discord", "Discord", "Discord Inc.")));
    }

    [Fact]
    public void A_failed_process_lookup_keeps_the_window_class_fallback()
    {
        // Elevated browser: the process name cannot be read, the native class still identifies it.
        Assert.True(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity(null, "Chrome_WidgetWin_1")));
        Assert.True(BlockedSites.IsBrowserWindow(new BrowserWindowIdentity(null, "MozillaWindowClass")));
        Assert.True(ForegroundSiteGuard.ShouldBlock(new BrowserWindowIdentity(null, "Chrome_WidgetWin_1"),
            "r/brasil - Reddit", null, SiteGuardMode.All, out string? site));
        Assert.Equal("Reddit", site);
        // A simple process-only lookup failure without a browser class still never blocks.
        Assert.False(ForegroundSiteGuard.ShouldBlock(null, "Lo-fi - YouTube - Google Chrome", out _));
    }

    [Fact]
    public void Electron_webview_and_steam_apps_are_never_blocked_even_when_the_title_mentions_reddit()
    {
        foreach (string process in new[] { "OpenCode", "Code", "Discord", "msedgewebview2", "steamwebhelper", "electron", "notepad", "meubrowser" })
        {
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "reddit.com/r/brasil - Reddit", SiteGuardMode.All, out _), process);
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "reddit.com/r/brasil - Reddit", "Reddit - Dive into anything", SiteGuardMode.All, out _), process);
            Assert.False(ForegroundSiteGuard.ShouldBlock(process, "Lo-fi - YouTube", SiteGuardMode.BreakRelease, out _), process);
        }
        // Embedded hosts stay rejected even if their version resource mentions a browser brand.
        foreach (string process in new[] { "msedgewebview2", "steamwebhelper", "electron" })
        {
            var window = new BrowserWindowIdentity(process, "Chrome_WidgetWin_1", "Microsoft Edge", "Microsoft Edge", "Microsoft Corporation");
            Assert.False(BlockedSites.IsBrowserWindow(window), process);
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

    [Fact]
    public void Real_browser_executables_expose_brand_metadata()
    {
        // The metadata path is exercised against a real browser executable when present on the machine.
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox", "firefox.exe"),
        ];
        string? exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null) return; // No browser installed in this environment: metadata matching is covered by the synthetic cases.

        BrowserExecutableInfo info = BrowserExecutableMetadata.Read(exe);
        var renamed = new BrowserWindowIdentity("meubrowser", exe.Contains("firefox", StringComparison.OrdinalIgnoreCase)
            ? "MozillaWindowClass" : "Chrome_WidgetWin_1", info.FileDescription, info.ProductName, info.CompanyName);
        Assert.True(BlockedSites.IsBrowserWindow(renamed), $"metadata of {exe}: {info}");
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

        watch.BeginApplicationSave();
        File.WriteAllText(_path, "{\"phoneBlockEnabled\":true}");
        watch.NoteApplicationSave();
        await Task.Delay(300);

        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task A_poll_during_an_in_flight_application_save_is_ignored()
    {
        File.WriteAllText(_path, "{}");
        using var watch = new SettingsTamperWatch(_path, TimeSpan.FromMilliseconds(40));
        int changes = 0;
        watch.ChangedExternally += () => Interlocked.Increment(ref changes);
        watch.Start();

        watch.BeginApplicationSave();
        File.WriteAllText(_path, "{\"phoneBlockEnabled\":true}");
        await Task.Delay(200);
        Assert.Equal(0, changes);
        watch.NoteApplicationSave();
        await Task.Delay(120);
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
