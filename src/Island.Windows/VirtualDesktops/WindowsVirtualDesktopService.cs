using System.Runtime.InteropServices;
using Island.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Island.Windows.VirtualDesktops;

/// <summary>
/// Windows virtual desktops through the shell's undocumented COM service (the one behind Win+Tab). The interface is
/// gated to the Windows 11 build it was verified on (see <see cref="VirtualDesktopBuildGate"/>); any other build,
/// a missing or changed interface, or a failed call makes <see cref="IsAvailable"/> false and the feature turns off.
/// Nothing is thrown to the caller. Creating the service is retried after 30 s, not on every call.
/// </summary>
/// <remarks>
/// All COM calls run on one dedicated MTA thread (<see cref="VirtualDesktopThread"/>); the caller waits only for a
/// short bounded time and otherwise gets the cached list or id. RCWs are released with FinalReleaseComObject as soon
/// as they are no longer needed.
/// </remarks>
public sealed class WindowsVirtualDesktopService : IVirtualDesktopService, IDisposable
{
    private static readonly Guid ImmersiveShellClsid = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid VirtualDesktopManagerInternalService = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
    private static readonly Guid VirtualDesktopIid = new("3F07F4BE-B107-441A-AF0F-39D82529072C");
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DesktopListCache = TimeSpan.FromSeconds(5);

    private readonly ILogger<WindowsVirtualDesktopService>? _logger;
    private readonly bool _supported;
    private readonly VirtualDesktopThread? _thread;
    private readonly TimeSpan _requestTimeout;
    private readonly object _cacheGate = new();
    private VirtualDesktopInfo[] _desktops = Array.Empty<VirtualDesktopInfo>();
    private long _desktopsUpdatedTicks;
    private long _nextAttemptTicks;
    private Guid? _currentDesktopId;
    private int _available;
    private int _probeQueued;
    private int _disposed;

    // Worker thread only.
    private IVirtualDesktopManagerInternal? _manager;

    public WindowsVirtualDesktopService(ILogger<WindowsVirtualDesktopService>? logger = null)
        : this(logger, VirtualDesktopBuildGate.IsCurrentBuildSupported(), DefaultRequestTimeout)
    {
    }

    internal WindowsVirtualDesktopService(ILogger<WindowsVirtualDesktopService>? logger, bool supported, TimeSpan? requestTimeout = null)
    {
        _logger = logger;
        _supported = supported;
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        if (!_supported) return;

        _thread = new VirtualDesktopThread(logger);
        _thread.Start();
        ScheduleProbe();
    }

    public bool IsAvailable
    {
        get
        {
            if (!_supported || Volatile.Read(ref _disposed) != 0) return false;
            if (Volatile.Read(ref _available) == 1) return true;
            if (DateTime.UtcNow.Ticks < Volatile.Read(ref _nextAttemptTicks)) return false;

            // The probe runs on the worker; a busy shell can never block this property.
            ScheduleProbe();
            return false;
        }
    }

    public IReadOnlyList<VirtualDesktopInfo> GetDesktops()
    {
        if (!_supported || Volatile.Read(ref _disposed) != 0) return Array.Empty<VirtualDesktopInfo>();
        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _nextAttemptTicks)) return Volatile.Read(ref _desktops);

        // Serve the cached list while it is fresh; an expired cache is refreshed with a bounded wait and the old
        // list is returned if the shell does not answer in time.
        long updated = Volatile.Read(ref _desktopsUpdatedTicks);
        if (updated == 0 || DateTime.UtcNow.Ticks - updated >= DesktopListCache.Ticks)
            RunOnWorker(RefreshDesktopsOnWorker);
        return Volatile.Read(ref _desktops);
    }

    public Guid? GetCurrentDesktopId()
    {
        if (!_supported || Volatile.Read(ref _disposed) != 0) return null;
        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _nextAttemptTicks))
        {
            lock (_cacheGate) return _currentDesktopId;
        }

        RunOnWorker(ReadCurrentOnWorker);
        lock (_cacheGate) return _currentDesktopId;
    }

    public bool SwitchTo(Guid desktopId)
    {
        if (!_supported || Volatile.Read(ref _disposed) != 0) return false;
        return RunOnWorker(() => SwitchOnWorker(desktopId));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        VirtualDesktopThread? thread = _thread;
        if (thread is null) return;

        thread.Post(ReleaseOnWorker);
        thread.Stop();
    }

    // ---- Caller side: bounded wait with abandonment ----

    private bool RunOnWorker(Func<bool> work)
    {
        VirtualDesktopThread? thread = _thread;
        if (thread is null) return false;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!thread.Post(() =>
            {
                bool result;
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    Drop(ex);
                    result = false;
                }
                completion.TrySetResult(result);
            }))
        {
            return false;
        }

        try
        {
            // On timeout the caller gives up and returns the cached state; the worker finishes and updates the cache.
            return completion.Task.Wait(_requestTimeout) && completion.Task.Result;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    private void ScheduleProbe()
    {
        VirtualDesktopThread? thread = _thread;
        if (thread is null) return;
        if (Interlocked.Exchange(ref _probeQueued, 1) != 0) return;

        if (!thread.Post(() =>
            {
                Volatile.Write(ref _probeQueued, 0);
                if (!EnsureManager()) return;
                if (RefreshDesktopsOnWorker()) ReadCurrentOnWorker();
            }))
        {
            Volatile.Write(ref _probeQueued, 0);
        }
    }

    // ---- Worker thread ----

    // Worker thread only. Null while the service cannot be created; retried after RetryAfterFailure.
    private bool EnsureManager()
    {
        if (_manager is not null) return true;
        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _nextAttemptTicks)) return false;

        object? shell = null;
        object? managerObject = null;
        try
        {
            var shellType = Type.GetTypeFromCLSID(ImmersiveShellClsid, throwOnError: true)!;
            shell = Activator.CreateInstance(shellType)!;
            var service = VirtualDesktopManagerInternalService;
            var iid = typeof(IVirtualDesktopManagerInternal).GUID;
            managerObject = ((IServiceProvider10)shell).QueryService(ref service, ref iid);
            _manager = (IVirtualDesktopManagerInternal)managerObject;
            managerObject = null;
            Volatile.Write(ref _nextAttemptTicks, 0L);
            Volatile.Write(ref _available, 1);
            return true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _nextAttemptTicks, DateTime.UtcNow.Add(RetryAfterFailure).Ticks);
            Volatile.Write(ref _available, 0);
            _logger?.LogWarning(ex, "Virtual desktops are unavailable; the Angry desktop lock is off.");
            return false;
        }
        finally
        {
            ReleaseCom(managerObject);
            ReleaseCom(shell);
        }
    }

    private bool RefreshDesktopsOnWorker()
    {
        if (!EnsureManager()) return false;

        try
        {
            _manager!.GetDesktops(out IObjectArray array);
            try
            {
                array.GetCount(out int count);
                var result = new VirtualDesktopInfo[count];
                for (int i = 0; i < count; i++)
                {
                    object? item = null;
                    try
                    {
                        var iid = VirtualDesktopIid;
                        array.GetAt(i, ref iid, out item);
                        if (item is not IVirtualDesktop desktop) throw new InvalidCastException("Unexpected virtual desktop object.");
                        result[i] = new VirtualDesktopInfo(desktop.GetId(), NameOf(desktop, i), i);
                    }
                    finally
                    {
                        ReleaseCom(item);
                    }
                }

                Volatile.Write(ref _desktops, result);
                Volatile.Write(ref _desktopsUpdatedTicks, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _available, 1);
                return true;
            }
            finally
            {
                ReleaseCom(array);
            }
        }
        catch (Exception ex)
        {
            Drop(ex);
            return false;
        }
    }

    private bool ReadCurrentOnWorker()
    {
        if (!EnsureManager()) return false;

        IVirtualDesktop? desktop = null;
        try
        {
            desktop = _manager!.GetCurrentDesktop();
            Guid? id = desktop is null ? null : desktop.GetId();
            lock (_cacheGate) _currentDesktopId = id;
            Volatile.Write(ref _available, 1);
            return id is not null;
        }
        catch (Exception ex)
        {
            Drop(ex);
            return false;
        }
        finally
        {
            ReleaseCom(desktop);
        }
    }

    private bool SwitchOnWorker(Guid desktopId)
    {
        if (!EnsureManager()) return false;

        try
        {
            _manager!.GetDesktops(out IObjectArray array);
            try
            {
                array.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    object? item = null;
                    try
                    {
                        var iid = VirtualDesktopIid;
                        array.GetAt(i, ref iid, out item);
                        if (item is not IVirtualDesktop desktop) continue;
                        if (desktop.GetId() != desktopId) continue;

                        _manager.SwitchDesktop(desktop);
                        lock (_cacheGate) _currentDesktopId = desktopId;
                        Volatile.Write(ref _available, 1);
                        return true;
                    }
                    finally
                    {
                        ReleaseCom(item);
                    }
                }

                return false;
            }
            finally
            {
                ReleaseCom(array);
            }
        }
        catch (Exception ex)
        {
            Drop(ex);
            return false;
        }
    }

    // Worker thread only. A failed call usually means the shell restarted: drop the service so it is created again.
    private void Drop(Exception ex)
    {
        ReleaseManager();
        Volatile.Write(ref _available, 0);
        Volatile.Write(ref _desktops, Array.Empty<VirtualDesktopInfo>());
        Volatile.Write(ref _desktopsUpdatedTicks, 0L);
        lock (_cacheGate) _currentDesktopId = null;
        _logger?.LogDebug(ex, "Virtual desktop call failed; it will be retried on the next use.");
    }

    private void ReleaseManager()
    {
        IVirtualDesktopManagerInternal? manager = _manager;
        _manager = null;
        ReleaseCom(manager);
    }

    private void ReleaseOnWorker()
    {
        Volatile.Write(ref _available, 0);
        ReleaseManager();
        Volatile.Write(ref _desktops, Array.Empty<VirtualDesktopInfo>());
        Volatile.Write(ref _desktopsUpdatedTicks, 0L);
        lock (_cacheGate) _currentDesktopId = null;
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try
        {
            if (Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
        }
        catch (Exception)
        {
            // Already released or not a COM object: nothing else to do.
        }
    }

    // Desktops nobody named report an empty name; the list shows them by position instead.
    private static string NameOf(IVirtualDesktop desktop, int index)
    {
        string name = string.Empty;
        IntPtr hstring = desktop.GetName();
        if (hstring != IntPtr.Zero)
        {
            try
            {
                IntPtr raw = WindowsGetStringRawBuffer(hstring, out uint length);
                name = Marshal.PtrToStringUni(raw, (int)length) ?? string.Empty;
            }
            finally
            {
                WindowsDeleteString(hstring);
            }
        }

        return string.IsNullOrWhiteSpace(name) ? $"Área de trabalho {index + 1}" : name.Trim();
    }

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);
}
