using Island.Core.Abstractions;
using Island.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Enumeration;

namespace Island.Windows.Devices;

/// <summary>Publishes real USB and Bluetooth presence transitions without treating pairing as a connection.</summary>
public sealed class WindowsDeviceNoticeSource : ISystemNoticeSource
{
    private const string UsbInterfaceGuid = "{A5DCBF10-6530-11D2-901F-00C04FB951ED}";
    private const string ConnectedProperty = "System.Devices.Aep.IsConnected";
    private const string ContainerProperty = "System.Devices.ContainerId";
    private const string AepContainerProperty = "System.Devices.Aep.ContainerId";
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string InstanceProperty = "System.Devices.DeviceInstanceId";
    private const string DisplayNameProperty = "System.ItemNameDisplay";

    private static readonly string[] RequestedBluetoothProperties =
    {
        ConnectedProperty, ContainerProperty, AepContainerProperty, AddressProperty, DisplayNameProperty,
    };

    /// <summary>
    /// How many watchers of each kind must finish their first enumeration before its devices count as a baseline.
    /// One USB watcher and two Bluetooth watchers (classic + LE).
    /// </summary>
    internal static IReadOnlyDictionary<DevicePresenceKind, int> DefaultBaseline { get; } =
        new Dictionary<DevicePresenceKind, int>
        {
            [DevicePresenceKind.Usb] = 1,
            [DevicePresenceKind.Bluetooth] = 2,
        };

    private readonly object _gate = new();
    private readonly DevicePresenceTracker _tracker = new();
    private readonly ILogger? _logger;
    private readonly Func<IDeviceWatcherAdapter> _usbFactory;
    private readonly Func<IDeviceWatcherAdapter> _bluetoothFactory;
    private readonly Func<IDeviceWatcherAdapter> _bluetoothLeFactory;
    private readonly IReadOnlyDictionary<DevicePresenceKind, int> _baselineTemplate;
    private readonly List<WatcherState> _watchers = new();
    private readonly Queue<Notice> _pendingNotices = new();
    private bool _started;
    private bool _disposed;
    private bool _drainingNotices;
    private readonly Dictionary<DevicePresenceKind, int> _baselineRemaining = new();

    public WindowsDeviceNoticeSource(ILogger<WindowsDeviceNoticeSource>? logger = null)
        : this(logger,
            CreateUsbWatcher,
            CreateBluetoothWatcher,
            CreateBluetoothLeWatcher,
            DefaultBaseline)
    {
    }

    internal WindowsDeviceNoticeSource(
        ILogger? logger,
        Func<IDeviceWatcherAdapter> usbFactory,
        Func<IDeviceWatcherAdapter> bluetoothFactory,
        Func<IDeviceWatcherAdapter> bluetoothLeFactory,
        IReadOnlyDictionary<DevicePresenceKind, int>? baseline = null)
    {
        _logger = logger;
        _usbFactory = usbFactory ?? throw new ArgumentNullException(nameof(usbFactory));
        _bluetoothFactory = bluetoothFactory ?? throw new ArgumentNullException(nameof(bluetoothFactory));
        _bluetoothLeFactory = bluetoothLeFactory ?? throw new ArgumentNullException(nameof(bluetoothLeFactory));
        _baselineTemplate = baseline ?? DefaultBaseline;
    }

    public event EventHandler<Notice>? NoticeRaised;

    internal bool IsDrainingNotices
    {
        get { lock (_gate) return _drainingNotices; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            _baselineRemaining.Clear();
            foreach ((DevicePresenceKind kind, int count) in _baselineTemplate)
                _baselineRemaining[kind] = count;
        }

        StartWatcher(DevicePresenceKind.Usb, _usbFactory);
        StartWatcher(DevicePresenceKind.Bluetooth, _bluetoothFactory);
        StartWatcher(DevicePresenceKind.Bluetooth, _bluetoothLeFactory);
    }

    private void StartWatcher(DevicePresenceKind kind, Func<IDeviceWatcherAdapter> factory)
    {
        IDeviceWatcherAdapter watcher;
        try { watcher = factory(); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not create {Kind} device watcher.", kind);
            CompleteBaseline(kind);
            return;
        }

        var state = new WatcherState(this, kind, watcher);
        watcher.Added += state.OnAdded;
        watcher.Updated += state.OnUpdated;
        watcher.Removed += state.OnRemoved;
        watcher.EnumerationCompleted += state.OnEnumerationCompleted;
        watcher.Stopped += state.OnStopped;

        Exception? startError = null;
        bool skipped;
        lock (_gate)
        {
            skipped = _disposed;
            if (!skipped)
            {
                _watchers.Add(state);
                try { watcher.Start(); }
                catch (Exception ex) { startError = ex; }
            }
        }

        if (skipped)
        {
            Detach(state);
            try { watcher.Stop(); } catch { }
            try { watcher.Dispose(); } catch { }
            return;
        }

        if (startError is not null)
        {
            _logger?.LogWarning(startError, "Could not start {Kind} device watcher.", kind);
            CompleteBaseline(state);
            Detach(state);
            lock (_gate) _watchers.Remove(state);
        }
    }

    private static IDeviceWatcherAdapter CreateUsbWatcher() => new WinRtDeviceWatcherAdapter(DeviceInformation.CreateWatcher(
        $"System.Devices.InterfaceClassGuid:=\"{UsbInterfaceGuid}\"",
        new[] { ContainerProperty, AepContainerProperty, DisplayNameProperty, InstanceProperty },
        DeviceInformationKind.DeviceInterface));

    private static IDeviceWatcherAdapter CreateBluetoothWatcher() => new WinRtDeviceWatcherAdapter(DeviceInformation.CreateWatcher(
        global::Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelector(),
        RequestedBluetoothProperties,
        DeviceInformationKind.AssociationEndpoint));

    private static IDeviceWatcherAdapter CreateBluetoothLeWatcher() => new WinRtDeviceWatcherAdapter(DeviceInformation.CreateWatcher(
        global::Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelector(),
        RequestedBluetoothProperties,
        DeviceInformationKind.AssociationEndpoint));

    private void OnAdded(WatcherState state, DeviceSnapshot info)
    {
        if (state.Kind == DevicePresenceKind.Usb)
        {
            Apply(state, EndpointKey(state.Kind, info.Id), GroupId(state.Kind, info), connected: true, Name(info));
            return;
        }

        Apply(state, EndpointKey(state.Kind, info.Id), GroupId(state.Kind, info), IsConnected(info), Name(info));
    }

    private void OnUpdated(WatcherState state, DeviceSnapshot update)
    {
        string endpointId = EndpointKey(state.Kind, update.Id);
        try
        {
            // Update payloads are partial. The tracker retains the old name, while the watcher identity supplies
            // the stable endpoint key. DeviceInformation.CreateFromIdAsync is deliberately avoided here: callbacks
            // must stay non-blocking and the requested properties are present in normal watcher updates.
            lock (_gate)
            {
                if (_disposed) return;
                var previous = _tracker.Current(endpointId);
                string groupId = ValidGroup(StringProperty(update, ContainerProperty))
                    ?? ValidGroup(StringProperty(update, AepContainerProperty))
                    ?? ValidGroup(StringProperty(update, AddressProperty))
                    ?? previous?.GroupId
                    ?? endpointId;
                string? name = StringProperty(update, DisplayNameProperty);
                bool connected = state.Kind == DevicePresenceKind.Usb
                    || (update.TryGetProperty(ConnectedProperty, out _)
                        ? BoolProperty(update, ConnectedProperty)
                        : previous?.Connected == true);
                QueueTransitionsLocked(_tracker.AddOrUpdate(state.Kind, endpointId, groupId, connected, name));
            }
        }
        catch (Exception ex) { _logger?.LogDebug(ex, "Ignoring malformed device update {Id}.", endpointId); }
    }

    private void OnRemoved(WatcherState state, string id) => Remove(state, EndpointKey(state.Kind, id));

    private void Apply(WatcherState state, string endpointId, string groupId, bool connected, string? name)
    {
        IReadOnlyList<DevicePresenceTransition> transitions;
        lock (_gate)
        {
            if (_disposed) return;
            transitions = _tracker.AddOrUpdate(state.Kind, endpointId, groupId, connected, name);
            QueueTransitionsLocked(transitions);
        }
    }

    private void Remove(WatcherState state, string endpointId)
    {
        IReadOnlyList<DevicePresenceTransition> transitions;
        lock (_gate)
        {
            if (_disposed) return;
            transitions = _tracker.Remove(endpointId);
            QueueTransitionsLocked(transitions);
        }
    }

    private void QueueTransitionsLocked(IReadOnlyList<DevicePresenceTransition> transitions)
    {
        bool startDrain = false;
        if (_disposed) return;
        foreach (DevicePresenceTransition transition in transitions)
        {
            bool usb = transition.Kind == DevicePresenceKind.Usb;
            string family = usb ? "USB" : "Bluetooth";
            string title = transition.Connected
                ? $"{family} conectado"
                : usb ? "USB removido" : "Bluetooth desconectado";
            string glyph = usb
                ? transition.Connected ? "usb-on" : "usb-off"
                : transition.Connected ? "bluetooth-on" : "bluetooth-off";
            string subtitle = string.Equals(transition.Name, transition.GroupId, StringComparison.OrdinalIgnoreCase)
                ? $"Dispositivo {family}"
                : transition.Name;
            _pendingNotices.Enqueue(new Notice(title, subtitle, glyph));
        }
        if (_pendingNotices.Count != 0 && !_drainingNotices)
        {
            _drainingNotices = true;
            startDrain = true;
        }
        if (startDrain) _ = Task.Run(DrainNotices);
    }

    private void DrainNotices()
    {
        while (true)
        {
            Notice notice;
            lock (_gate)
            {
                if (_disposed)
                {
                    _pendingNotices.Clear();
                    _drainingNotices = false;
                    return;
                }
                if (_pendingNotices.Count == 0)
                {
                    _drainingNotices = false;
                    return;
                }
                notice = _pendingNotices.Dequeue();
            }
            try { NoticeRaised?.Invoke(this, notice); }
            catch (Exception ex) { _logger?.LogWarning(ex, "System device notice subscriber failed."); }
        }
    }

    private void OnEnumerationCompleted(WatcherState state) => CompleteBaseline(state);

    private void OnStopped(WatcherState state)
    {
        if (!state.EnumerationCompleted) CompleteBaseline(state);
    }

    private void CompleteBaseline(WatcherState state)
    {
        lock (_gate)
        {
            if (state.EnumerationCompleted) return;
            state.EnumerationCompleted = true;
            if (!_baselineRemaining.TryGetValue(state.Kind, out int remaining)) return;
            remaining--;
            _baselineRemaining[state.Kind] = remaining;
            if (remaining == 0) _tracker.CompleteBaseline(state.Kind);
        }
    }

    private void CompleteBaseline(DevicePresenceKind kind)
    {
        lock (_gate)
        {
            if (!_baselineRemaining.TryGetValue(kind, out int remaining)) return;
            remaining--;
            _baselineRemaining[kind] = remaining;
            if (remaining == 0) _tracker.CompleteBaseline(kind);
        }
    }

    public void Dispose()
    {
        WatcherState[] states;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingNotices.Clear();
            states = _watchers.ToArray();
            _watchers.Clear();
        }

        foreach (WatcherState state in states)
        {
            Detach(state);
            try { state.Watcher.Stop(); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Stopping device watcher failed."); }
            try { state.Watcher.Dispose(); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Disposing device watcher failed."); }
        }
    }

    internal static string ResolveGroupId(DevicePresenceKind kind,
        string? container, string? aepContainer, string? address, string? instanceId, string fallbackId) =>
        ValidGroup(container)
        ?? ValidGroup(aepContainer)
        ?? ValidGroup(kind == DevicePresenceKind.Bluetooth ? address : null)
        ?? ValidGroup(instanceId)
        ?? fallbackId;

    private static string GroupId(DevicePresenceKind kind, DeviceSnapshot info) => ResolveGroupId(kind,
        StringProperty(info, ContainerProperty),
        StringProperty(info, AepContainerProperty),
        StringProperty(info, AddressProperty),
        StringProperty(info, InstanceProperty),
        info.Id);

    internal static string EndpointKey(DevicePresenceKind kind, string id) => $"{kind}:{id}";

    private static string? ValidGroup(string? value) =>
        string.IsNullOrWhiteSpace(value) || Guid.TryParse(value, out Guid guid) && guid == Guid.Empty
            ? null
            : value;

    private static string? Name(DeviceSnapshot info) =>
        string.IsNullOrWhiteSpace(info.Name) ? StringProperty(info, DisplayNameProperty) : info.Name;

    private static bool IsConnected(DeviceSnapshot info) => BoolProperty(info, ConnectedProperty);

    private static string? StringProperty(DeviceSnapshot info, string key) =>
        info.TryGetProperty(key, out object? value) ? value?.ToString() : null;

    private static bool BoolProperty(DeviceSnapshot info, string key) =>
        info.TryGetProperty(key, out object? value) && value is bool connected && connected;

    private static void Detach(WatcherState state)
    {
        state.Watcher.Added -= state.OnAdded;
        state.Watcher.Updated -= state.OnUpdated;
        state.Watcher.Removed -= state.OnRemoved;
        state.Watcher.EnumerationCompleted -= state.OnEnumerationCompleted;
        state.Watcher.Stopped -= state.OnStopped;
    }

    private sealed class WatcherState
    {
        public WatcherState(WindowsDeviceNoticeSource owner, DevicePresenceKind kind, IDeviceWatcherAdapter watcher)
        {
            Owner = owner;
            Kind = kind;
            Watcher = watcher;
            OnAdded = info => owner.OnAdded(this, info);
            OnUpdated = update => owner.OnUpdated(this, update);
            OnRemoved = id => owner.OnRemoved(this, id);
            OnEnumerationCompleted = () => owner.OnEnumerationCompleted(this);
            OnStopped = () => owner.OnStopped(this);
        }

        public DevicePresenceKind Kind { get; }
        public IDeviceWatcherAdapter Watcher { get; }
        public bool EnumerationCompleted { get; set; }
        public Action<DeviceSnapshot> OnAdded { get; }
        public Action<DeviceSnapshot> OnUpdated { get; }
        public Action<string> OnRemoved { get; }
        public Action OnEnumerationCompleted { get; }
        public Action OnStopped { get; }
        private WindowsDeviceNoticeSource Owner { get; }
    }
}
