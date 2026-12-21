using Windows.Devices.Enumeration;
using Windows.Foundation;

namespace Island.Windows.Devices;

/// <summary>Plain snapshot of a watcher payload, read lazily so malformed updates fail inside the source's guard.</summary>
internal sealed class DeviceSnapshot
{
    private readonly Func<string, (bool Found, object? Value)> _read;
    private readonly Func<string?> _name;

    public DeviceSnapshot(string id, Func<string, (bool Found, object? Value)> read, Func<string?>? name = null)
    {
        Id = id;
        _read = read;
        _name = name ?? (() => null);
    }

    public string Id { get; }

    public string? Name => _name();

    public bool TryGetProperty(string key, out object? value)
    {
        var (found, stored) = _read(key);
        value = stored;
        return found;
    }
}

internal interface IDeviceWatcherAdapter : IDisposable
{
    event Action<DeviceSnapshot>? Added;
    event Action<DeviceSnapshot>? Updated;
    event Action<string>? Removed;
    event Action? EnumerationCompleted;
    event Action? Stopped;

    void Start();
    void Stop();
}

/// <summary>Adapts a WinRT <see cref="DeviceWatcher"/> to plain events that tests can fake.</summary>
internal sealed class WinRtDeviceWatcherAdapter : IDeviceWatcherAdapter
{
    private readonly DeviceWatcher _watcher;
    private readonly TypedEventHandler<DeviceWatcher, DeviceInformation> _onAdded;
    private readonly TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> _onUpdated;
    private readonly TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> _onRemoved;
    private readonly TypedEventHandler<DeviceWatcher, object> _onEnumerationCompleted;
    private readonly TypedEventHandler<DeviceWatcher, object> _onStopped;

    public WinRtDeviceWatcherAdapter(DeviceWatcher watcher)
    {
        _watcher = watcher;
        _onAdded = (_, info) => Added?.Invoke(FromInformation(info));
        _onUpdated = (_, update) => Updated?.Invoke(FromUpdate(update));
        _onRemoved = (_, update) => Removed?.Invoke(update.Id);
        _onEnumerationCompleted = (_, _) => EnumerationCompleted?.Invoke();
        _onStopped = (_, _) => Stopped?.Invoke();
        watcher.Added += _onAdded;
        watcher.Updated += _onUpdated;
        watcher.Removed += _onRemoved;
        watcher.EnumerationCompleted += _onEnumerationCompleted;
        watcher.Stopped += _onStopped;
    }

    public event Action<DeviceSnapshot>? Added;
    public event Action<DeviceSnapshot>? Updated;
    public event Action<string>? Removed;
    public event Action? EnumerationCompleted;
    public event Action? Stopped;

    public void Start() => _watcher.Start();

    public void Stop() => _watcher.Stop();

    public void Dispose()
    {
        _watcher.Added -= _onAdded;
        _watcher.Updated -= _onUpdated;
        _watcher.Removed -= _onRemoved;
        _watcher.EnumerationCompleted -= _onEnumerationCompleted;
        _watcher.Stopped -= _onStopped;
    }

    private static DeviceSnapshot FromInformation(DeviceInformation info) =>
        new(info.Id,
            key => info.Properties.TryGetValue(key, out object? value) ? (true, value) : (false, null),
            () => info.Name);

    private static DeviceSnapshot FromUpdate(DeviceInformationUpdate update) =>
        new(update.Id,
            key => update.Properties.TryGetValue(key, out object? value) ? (true, value) : (false, null));
}
