using Island.Core.Abstractions;
using Island.Core.Fakes;
using Island.Core.Focus;
using Island.Windows.Focus;

namespace Island.Windows.Tests;

/// <summary>
/// The watchdog service with fakes only: no real audio device, no real color filter, no real port
/// (heartbeats are driven through the internal entry point the TCP loop also calls).
/// </summary>
public class TampermonkeyWatchdogServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly ColorFilterState DefaultColors = new(Active: false, FilterType: 0, HotkeyEnabled: 0, Configuration: string.Empty);

    private sealed class FakeStore(TampermonkeyWatchdogState? initial = null) : ITampermonkeyWatchdogStore
    {
        public TampermonkeyWatchdogState? Saved { get; private set; } = initial;

        public int ClearCount { get; private set; }

        public TampermonkeyWatchdogState? Load() => Saved;

        public void Save(TampermonkeyWatchdogState state) => Saved = state;

        public void Clear()
        {
            ClearCount++;
            Saved = null;
        }
    }

    private sealed class Harness
    {
        public FakeVolumeService Volume { get; } = new();
        public FakeColorFilterService Colors { get; } = new(DefaultColors);
        public ManualScheduler Scheduler { get; } = new();
        public FakeStore Store { get; set; } = new();
        public TampermonkeyWatchdogService Service { get; set; } = null!;

        public DateTimeOffset Now { get; set; } = T0;
        public bool Browsable { get; set; } = true;
        public int MissingCount { get; set; }
    }

    private static Harness Create(FakeStore? store = null)
    {
        var harness = new Harness();
        if (store is not null) harness.Store = store;
        var service = new TampermonkeyWatchdogService(
            harness.Volume,
            harness.Colors,
            harness.Scheduler,
            clock: () => harness.Now,
            hasBrowsablePageForSource: _ => harness.Browsable,
            store: harness.Store);
        harness.Service = service;
        service.ScriptMissing += () => harness.MissingCount++;
        return harness;
    }

    [Fact]
    public void Silence_with_a_browser_page_open_punishes_once_and_a_returning_heartbeat_restores()
    {
        Harness h = Create();
        using var _ = h.Service;
        Assert.False(h.Volume.Current.IsMuted);

        h.Service.OnHeartbeatReceived();
        Assert.True(h.Service.IsArmed);
        Assert.Equal(1, h.Scheduler.PendingCount);

        // Script disappears: 181 s pass with a browsable page open.
        h.Now = T0.AddSeconds(181);
        h.Scheduler.Advance(TimeSpan.FromSeconds(181));

        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal(1, h.Colors.ApplyInvertedCount);
        Assert.Equal(1, h.MissingCount);
        Assert.NotNull(h.Store.Saved);
        Assert.False(h.Store.Saved!.PreviousMuted);
        Assert.Equal(DefaultColors, h.Store.Saved.PreviousColorFilter);

        // Still gone: no second punishment, no second notice.
        h.Now = h.Now.AddMinutes(10);
        h.Scheduler.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, h.Colors.ApplyInvertedCount);
        Assert.Equal(1, h.MissingCount);

        // Script returns: previous sound and colors are restored, the persisted punishment is cleared.
        h.Service.OnHeartbeatReceived();

        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(1, h.Colors.RestoreCount);
        Assert.Equal(DefaultColors, h.Colors.LastRestored);
        Assert.Null(h.Store.Saved);
        Assert.Equal(1, h.Store.ClearCount);
        Assert.False(h.Service.IsPunished);
    }

    [Fact]
    public void Silence_without_a_browsable_page_never_punishes_until_one_opens()
    {
        Harness h = Create();
        using var _ = h.Service;
        h.Browsable = false;

        h.Service.OnHeartbeatReceived();
        h.Now = T0.AddSeconds(181);
        h.Scheduler.Advance(TimeSpan.FromSeconds(181));

        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(0, h.Colors.ApplyInvertedCount);
        Assert.Equal(1, h.Scheduler.PendingCount); // deferred recheck, not polling

        h.Browsable = true;
        h.Now = h.Now.Add(UserscriptWatchdog.RecheckAfter);
        h.Scheduler.Advance(UserscriptWatchdog.RecheckAfter);

        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal(1, h.Colors.ApplyInvertedCount);
    }

    [Fact]
    public async Task Native_browser_detection_ignores_hidden_and_minimized_windows_with_page_titles()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                var browsers = new HashSet<string> { process.ProcessName };
                var window = new System.Windows.Window
                {
                    Title = "Example page - Test browser",
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Left = -10000,
                    Top = -10000,
                    Width = 100,
                    Height = 100,
                };
                try
                {
                    window.Show();
                    Assert.True(TampermonkeyWatchdogService.HasBrowsablePage(browsers));

                    window.WindowState = System.Windows.WindowState.Minimized;
                    Assert.False(TampermonkeyWatchdogService.HasBrowsablePage(browsers));

                    window.WindowState = System.Windows.WindowState.Normal;
                    Assert.True(TampermonkeyWatchdogService.HasBrowsablePage(browsers));

                    window.Hide();
                    Assert.False(TampermonkeyWatchdogService.HasBrowsablePage(browsers));
                }
                finally { window.Close(); }

                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Never_seen_script_never_punishes()
    {
        Harness h = Create();
        using var _ = h.Service;

        h.Now = T0.AddHours(3);
        h.Scheduler.Advance(TimeSpan.FromHours(3));

        Assert.False(h.Volume.Current.IsMuted);
        Assert.Equal(0, h.Colors.ApplyInvertedCount);
        Assert.Equal(0, h.MissingCount);
    }

    [Fact]
    public void Previously_muted_sound_stays_muted_after_restore()
    {
        Harness h = Create();
        using var _ = h.Service;
        h.Volume.SetMuted(true); // the user had already muted before the script vanished

        h.Service.OnHeartbeatReceived();
        h.Now = T0.AddSeconds(181);
        h.Scheduler.Advance(TimeSpan.FromSeconds(181));
        Assert.True(h.Store.Saved!.PreviousMuted);

        h.Service.OnHeartbeatReceived();

        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal(1, h.Colors.RestoreCount);
    }

    [Fact]
    public void Persisted_punishment_is_reapplied_on_start_and_restored_by_a_heartbeat()
    {
        var previousColors = new ColorFilterState(Active: false, FilterType: 3, HotkeyEnabled: 0, Configuration: string.Empty);
        var store = new FakeStore(new TampermonkeyWatchdogState(PreviousMuted: false, PreviousColorFilter: previousColors, LastHeartbeatUtc: T0, Source: "edge-x9"));
        Harness h = Create(store);

        h.Service.Start();
        using (h.Service)
        {
            Assert.True(h.Volume.Current.IsMuted);
            Assert.Equal(1, h.Colors.ApplyInvertedCount);
            Assert.True(h.Service.IsPunished);

            // A heartbeat from another instance does not lift this instance's punishment.
            h.Service.OnHeartbeatReceived("chrome-other1");
            Assert.True(h.Volume.Current.IsMuted);
            Assert.NotNull(h.Store.Saved);

            h.Service.OnHeartbeatReceived("edge-x9");

            Assert.False(h.Volume.Current.IsMuted);
            Assert.Equal(previousColors, h.Colors.LastRestored);
            Assert.Null(h.Store.Saved);
        }
    }

    [Fact]
    public void One_silent_instance_punishes_while_another_keeps_pinging()
    {
        Harness h = Create();
        using var _ = h.Service;

        h.Service.OnHeartbeatReceived("edge-inst1");
        h.Now = T0.AddSeconds(100);
        h.Service.OnHeartbeatReceived("chrome-inst2");

        // Edge goes silent from here; Chrome keeps pinging every 30 s (fresh at the Edge deadline).
        h.Now = T0.AddSeconds(150);
        h.Service.OnHeartbeatReceived("chrome-inst2");
        h.Now = T0.AddSeconds(180);
        h.Service.OnHeartbeatReceived("chrome-inst2");
        h.Scheduler.Advance(TimeSpan.FromSeconds(180));

        Assert.True(h.Volume.Current.IsMuted);
        Assert.Equal("edge-inst1", h.Store.Saved!.Source);
        Assert.Equal(1, h.MissingCount);

        // Chrome pinging again does not restore; the Edge instance returning does.
        h.Service.OnHeartbeatReceived("chrome-inst2");
        Assert.True(h.Volume.Current.IsMuted);

        h.Service.OnHeartbeatReceived("edge-inst1");
        Assert.False(h.Volume.Current.IsMuted);
        Assert.Null(h.Store.Saved);
    }

    [Theory]
    [InlineData("GET /heartbeat?k=dynamic-island-guard-v1-9f27c4b8 HTTP/1.1", true)]
    [InlineData("GET /heartbeat?k=dynamic-island-guard-v1-9f27c4b8&src=edge-ab12 HTTP/1.1", true)]
    [InlineData("GET /heartbeat?k=wrong HTTP/1.1", false)]
    [InlineData("POST /heartbeat?k=dynamic-island-guard-v1-9f27c4b8 HTTP/1.1", false)]
    [InlineData("GET /other?k=dynamic-island-guard-v1-9f27c4b8 HTTP/1.1", false)]
    [InlineData("", false)]
    public void IsValidHeartbeat_requires_the_shared_token_on_the_heartbeat_path(string firstLine, bool expected)
    {
        Assert.Equal(expected, TampermonkeyWatchdogService.IsValidHeartbeat(firstLine + "\r\nHost: 127.0.0.1\r\n\r\n"));
    }

    [Theory]
    [InlineData("GET /heartbeat?k=dynamic-island-guard-v1-9f27c4b8&src=edge-ab12 HTTP/1.1", true, "edge-ab12")]
    [InlineData("GET /heartbeat?k=dynamic-island-guard-v1-9f27c4b8 HTTP/1.1", false, "")]
    [InlineData("GET /heartbeat?src=chrome-zz99&k=dynamic-island-guard-v1-9f27c4b8 HTTP/1.1", true, "chrome-zz99")]
    [InlineData("GET /heartbeat?k=dynamic-island-guard-v1-9f27c4b8&src=bad%20source HTTP/1.1", false, "")]
    public void TryGetSource_extracts_and_normalizes_the_instance(string firstLine, bool expectedFound, string expectedSource)
    {
        bool found = TampermonkeyWatchdogService.TryGetSource(firstLine + "\r\nHost: 127.0.0.1\r\n\r\n", out string source);

        Assert.Equal(expectedFound, found);
        Assert.Equal(expectedSource, source);
    }

    [Theory]
    [InlineData("Nova guia", true)]
    [InlineData("about:blank", true)]
    [InlineData("Configurações - Microsoft Edge", true)]
    [InlineData("(2) Página inicial / X - Microsoft Edge", false)]
    [InlineData("WorldGuessr - Geografia - Google Chrome", false)]
    public void Privileged_browser_titles_do_not_count_as_browsable_pages(string title, bool expected)
    {
        Assert.Equal(expected, TampermonkeyWatchdogService.IsPrivilegedBrowserTitle(title));
    }
}
