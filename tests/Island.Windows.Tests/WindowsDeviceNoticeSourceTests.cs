using System.Collections.Concurrent;
using Island.Core.Models;
using Island.Windows.Devices;

namespace Island.Windows.Tests;

public sealed class WindowsDeviceNoticeSourceTests
{
    private const string ConnectedProperty = "System.Devices.Aep.IsConnected";
    private const string ContainerProperty = "System.Devices.ContainerId";
    private const string DisplayNameProperty = "System.ItemNameDisplay";

    [Fact]
    public void Default_baseline_matches_the_three_watchers()
    {
        Assert.Equal(1, WindowsDeviceNoticeSource.DefaultBaseline[DevicePresenceKind.Usb]);
        Assert.Equal(2, WindowsDeviceNoticeSource.DefaultBaseline[DevicePresenceKind.Bluetooth]);
    }

    [Fact]
    public void ResolveGroupId_prefers_container_then_aep_then_bluetooth_address_then_instance()
    {
        Assert.Equal("container", WindowsDeviceNoticeSource.ResolveGroupId(
            DevicePresenceKind.Usb, "container", "aep", "address", "instance", "fallback"));
        Assert.Equal("aep", WindowsDeviceNoticeSource.ResolveGroupId(
            DevicePresenceKind.Usb, Guid.Empty.ToString(), "aep", "address", "instance", "fallback"));
        Assert.Equal("address", WindowsDeviceNoticeSource.ResolveGroupId(
            DevicePresenceKind.Bluetooth, null, " ", "address", "instance", "fallback"));
        Assert.Equal("instance", WindowsDeviceNoticeSource.ResolveGroupId(
            DevicePresenceKind.Usb, null, null, "address", "instance", "fallback"));
        Assert.Equal("fallback", WindowsDeviceNoticeSource.ResolveGroupId(
            DevicePresenceKind.Bluetooth, null, null, null, "", "fallback"));
    }

    [Fact]
    public void Baseline_is_silent_until_both_bluetooth_watchers_complete()
    {
        var usb = new FakeWatcher();
        var bt = new FakeWatcher();
        var ble = new FakeWatcher();
        using var source = Create(usb, bt, ble);
        var notices = new ConcurrentQueue<Notice>();
        source.NoticeRaised += (_, notice) => notices.Enqueue(notice);
        source.Start();

        Assert.Equal(1, usb.StartCount);
        Assert.Equal(1, bt.StartCount);
        Assert.Equal(1, ble.StartCount);

        usb.RaiseEnumerationCompleted();
        // Connected device discovered before the Bluetooth baseline finishes: silent baseline.
        bt.RaiseAdded(Connected("aep-baseline", "Headset", "container-1"));
        ble.RaiseEnumerationCompleted();
        bt.RaiseEnumerationCompleted();

        bt.RaiseAdded(Connected("aep-new", "Mouse", "container-2"));
        Assert.True(SpinWait.SpinUntil(() => notices.Count >= 1, TimeSpan.FromSeconds(2)));
        Notice notice = Assert.Single(notices);
        Assert.Equal("Bluetooth conectado", notice.Title);
        Assert.Equal("Mouse", notice.Subtitle);
    }

    [Fact]
    public void Usb_added_is_always_connected_and_reports_after_usb_baseline()
    {
        var usb = new FakeWatcher();
        var bt = new FakeWatcher();
        var ble = new FakeWatcher();
        using var source = Create(usb, bt, ble);
        var notices = new ConcurrentQueue<Notice>();
        source.NoticeRaised += (_, notice) => notices.Enqueue(notice);
        source.Start();

        usb.RaiseAdded(Snapshot("usb-0", "Drive", new()
        {
            [ContainerProperty] = "container-usb",
            [DisplayNameProperty] = "Pent Drive",
        }));
        usb.RaiseEnumerationCompleted();
        usb.RaiseAdded(Snapshot("usb-1", null, new()
        {
            [ContainerProperty] = "container-usb-2",
            [DisplayNameProperty] = "Camera",
        }));

        Assert.True(SpinWait.SpinUntil(() => notices.Count >= 1, TimeSpan.FromSeconds(2)));
        Notice notice = Assert.Single(notices);
        Assert.Equal("USB conectado", notice.Title);
        Assert.Equal("Camera", notice.Subtitle);
        Assert.Equal("usb-on", notice.Glyph);
    }

    [Fact]
    public void Factory_failure_completes_its_baseline_and_other_watchers_still_start()
    {
        var usb = new FakeWatcher();
        var ble = new FakeWatcher();
        using var source = new WindowsDeviceNoticeSource(
            null,
            () => usb,
            () => throw new InvalidOperationException("bluetooth watcher unavailable"),
            () => ble);
        var notices = new ConcurrentQueue<Notice>();
        source.NoticeRaised += (_, notice) => notices.Enqueue(notice);

        source.Start();

        Assert.Equal(1, usb.StartCount);
        Assert.Equal(1, ble.StartCount);
        ble.RaiseEnumerationCompleted();
        ble.RaiseAdded(Connected("aep-1", "Headset", "container-1"));

        Assert.True(SpinWait.SpinUntil(() => notices.Count >= 1, TimeSpan.FromSeconds(2)));
        Assert.Equal("Headset", Assert.Single(notices).Subtitle);
    }

    [Fact]
    public void Start_failure_completes_its_baseline_and_does_not_block_the_other_watcher()
    {
        var usb = new FakeWatcher();
        var bt = new FakeWatcher { StartException = new InvalidOperationException("start failed") };
        var ble = new FakeWatcher();
        using var source = Create(usb, bt, ble);
        var notices = new ConcurrentQueue<Notice>();
        source.NoticeRaised += (_, notice) => notices.Enqueue(notice);

        Exception? exception = Record.Exception(source.Start);

        Assert.Null(exception);
        Assert.Equal(1, ble.StartCount);
        ble.RaiseEnumerationCompleted();
        ble.RaiseAdded(Connected("aep-le", "Keyboard", "container-le"));

        Assert.True(SpinWait.SpinUntil(() => notices.Count >= 1, TimeSpan.FromSeconds(2)));
        Assert.Equal("Keyboard", Assert.Single(notices).Subtitle);
    }

    [Fact]
    public void Malformed_update_is_swallowed_and_source_keeps_working()
    {
        var usb = new FakeWatcher();
        var bt = new FakeWatcher();
        var ble = new FakeWatcher();
        using var source = Create(usb, bt, ble);
        var notices = new ConcurrentQueue<Notice>();
        source.NoticeRaised += (_, notice) => notices.Enqueue(notice);
        source.Start();
        usb.RaiseEnumerationCompleted();
        bt.RaiseEnumerationCompleted();
        ble.RaiseEnumerationCompleted();

        var malformed = new DeviceSnapshot("bad-id", _ => throw new InvalidOperationException("malformed payload"));
        Exception? exception = Record.Exception(() => bt.RaiseUpdated(malformed));
        Assert.Null(exception);

        bt.RaiseAdded(Connected("aep-ok", "Headset", "container-ok"));
        Assert.True(SpinWait.SpinUntil(() => notices.Count >= 1, TimeSpan.FromSeconds(2)));
        Notice notice = Assert.Single(notices);
        Assert.Equal("Headset", notice.Subtitle);
    }

    [Fact]
    public void Dispose_stops_draining_pending_notices_after_the_in_flight_one()
    {
        var usb = new FakeWatcher();
        var bt = new FakeWatcher();
        var ble = new FakeWatcher();
        var source = Create(usb, bt, ble);
        var notices = new ConcurrentQueue<Notice>();
        using var firstStarted = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        source.NoticeRaised += (_, notice) =>
        {
            notices.Enqueue(notice);
            if (notice.Subtitle == "First")
            {
                firstStarted.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        };
        source.Start();
        usb.RaiseEnumerationCompleted();
        bt.RaiseEnumerationCompleted();
        ble.RaiseEnumerationCompleted();

        bt.RaiseAdded(Connected("aep-1", "First", "container-1"));
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(3)));
        bt.RaiseAdded(Connected("aep-2", "Second", "container-2"));

        source.Dispose();
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !source.IsDrainingNotices, TimeSpan.FromSeconds(3)));

        Notice notice = Assert.Single(notices);
        Assert.Equal("First", notice.Subtitle);
        Assert.Equal(1, bt.StopCount);
        Assert.Equal(1, bt.DisposeCount);
    }

    private static WindowsDeviceNoticeSource Create(FakeWatcher usb, FakeWatcher bt, FakeWatcher ble) =>
        new(null, () => usb, () => bt, () => ble);

    private static DeviceSnapshot Connected(string id, string name, string container) =>
        Snapshot(id, name, new()
        {
            [ConnectedProperty] = true,
            [ContainerProperty] = container,
            [DisplayNameProperty] = name,
        });

    private static DeviceSnapshot Snapshot(string id, string? name, Dictionary<string, object?> properties) =>
        new(id, key => properties.TryGetValue(key, out object? value) ? (true, value) : (false, null), () => name);

    private sealed class FakeWatcher : IDeviceWatcherAdapter
    {
        public event Action<DeviceSnapshot>? Added;
        public event Action<DeviceSnapshot>? Updated;
        public event Action<string>? Removed;
        public event Action? EnumerationCompleted;
        public event Action? Stopped;

        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }
        public Exception? StartException { get; set; }

        public void Start()
        {
            StartCount++;
            if (StartException is { } error) throw error;
        }

        public void Stop() => StopCount++;
        public void Dispose() => DisposeCount++;

        public void RaiseAdded(DeviceSnapshot snapshot) => Added?.Invoke(snapshot);
        public void RaiseUpdated(DeviceSnapshot snapshot) => Updated?.Invoke(snapshot);
        public void RaiseRemoved(string id) => Removed?.Invoke(id);
        public void RaiseEnumerationCompleted() => EnumerationCompleted?.Invoke();
        public void RaiseStopped() => Stopped?.Invoke();
    }
}
