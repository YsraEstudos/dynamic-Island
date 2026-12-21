using System.Runtime.InteropServices;
using Island.Windows.Interop;

namespace Island.Windows.Display;

/// <summary>
/// All rectangles in physical pixels. DpiScale = dpi/96 (1.0, 1.25, 1.5, 2.0...).
/// <see cref="DevicePath"/> is the stable monitor identity (EnumDisplayDevices monitor DeviceID, e.g. MONITOR\DEL41A1\{...}\0004),
/// falling back to the GDI device name (\\.\DISPLAY1) when the monitor child cannot be queried.
/// <see cref="FriendlyName"/> is a human-readable panel name when the system reports one.
/// </summary>
public readonly record struct MonitorInfo(
    int Index, bool IsPrimary,
    int X, int Y, int Width, int Height,
    int WorkX, int WorkY, int WorkWidth, int WorkHeight,
    double DpiScale,
    string DevicePath = "",
    string FriendlyName = "");

public sealed class MonitorService
{
    private const double BaseDpi = 96.0;

    private readonly Func<IReadOnlyList<MonitorInfo>> _enumerate;

    public MonitorService() : this(EnumerateMonitors) { }

    internal MonitorService(Func<IReadOnlyList<MonitorInfo>> enumerate) => _enumerate = enumerate;

    /// <summary>Enumerates monitors fresh on each call. Index 0 is always the primary monitor.</summary>
    public IReadOnlyList<MonitorInfo> GetMonitors() => _enumerate();

    /// <summary>Monitor work area in physical pixels plus the monitor DPI scale (0 when it could not be read).</summary>
    public readonly record struct WorkAreaPixels(int X, int Y, int Width, int Height, double DpiScale);

    /// <summary>Work area of the monitor that holds <paramref name="hwnd"/>.</summary>
    public static bool TryWorkAreaForWindow(IntPtr hwnd, out WorkAreaPixels area)
    {
        area = default;
        if (hwnd == IntPtr.Zero) return false;
        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return TryWorkArea(monitor, out area);
    }

    /// <summary>Work area of the monitor that holds a physical screen point.</summary>
    public static bool TryWorkAreaForPoint(int pixelX, int pixelY, out WorkAreaPixels area)
    {
        var point = new NativeMethods.POINT { x = pixelX, y = pixelY };
        IntPtr monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return TryWorkArea(monitor, out area);
    }

    private static bool TryWorkArea(IntPtr hMonitor, out WorkAreaPixels area)
    {
        area = default;
        if (hMonitor == IntPtr.Zero) return false;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref info)) return false;
        int width = info.rcWork.Right - info.rcWork.Left;
        int height = info.rcWork.Bottom - info.rcWork.Top;
        if (width <= 0 || height <= 0) return false;
        area = new WorkAreaPixels(info.rcWork.Left, info.rcWork.Top, width, height, GetDpiScaleOrZero(hMonitor));
        return true;
    }

    /// <summary>Effective DPI scale, or 0 when GetDpiForMonitor is unavailable so callers can use their own fallback.</summary>
    private static double GetDpiScaleOrZero(IntPtr hMonitor)
    {
        try
        {
            int hr = NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _);
            if (hr == 0 && dpiX > 0) return dpiX / BaseDpi;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // shcore unavailable.
        }
        return 0;
    }

    private static IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var handles = new List<IntPtr>();
        NativeMethods.MonitorEnumProc collect = (hMonitor, _, _, _) =>
        {
            handles.Add(hMonitor);
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, collect, IntPtr.Zero);

        var entries = new List<(bool IsPrimary, NativeMethods.MONITORINFOEX Info, double Scale, string DevicePath, string FriendlyName)>(handles.Count);
        foreach (var handle in handles)
        {
            var info = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
            if (!NativeMethods.GetMonitorInfoExW(handle, ref info)) continue;
            var (devicePath, friendlyName) = GetDisplayIdentity(info.szDevice);
            entries.Add(((info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0, info, GetDpiScale(handle), devicePath, friendlyName));
        }

        if (entries.Count == 0)
            return new[] { FallbackMonitor() };

        // Stable sort keeps enumeration order for the non-primary monitors.
        var ordered = entries.OrderByDescending(e => e.IsPrimary).ToList();
        var result = new MonitorInfo[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            var (isPrimary, m, scale, devicePath, friendlyName) = ordered[i];
            result[i] = new MonitorInfo(
                Index: i,
                IsPrimary: isPrimary,
                X: m.rcMonitor.Left,
                Y: m.rcMonitor.Top,
                Width: m.rcMonitor.Right - m.rcMonitor.Left,
                Height: m.rcMonitor.Bottom - m.rcMonitor.Top,
                WorkX: m.rcWork.Left,
                WorkY: m.rcWork.Top,
                WorkWidth: m.rcWork.Right - m.rcWork.Left,
                WorkHeight: m.rcWork.Bottom - m.rcWork.Top,
                DpiScale: scale,
                DevicePath: devicePath,
                FriendlyName: friendlyName);
        }
        return result;
    }

    /// <summary>
    /// Resolves the stable device path and friendly name for a GDI monitor name using EnumDisplayDevices:
    /// the first call with the adapter's device name yields the attached monitor (its DeviceID is the identity).
    /// </summary>
    private static (string DevicePath, string FriendlyName) GetDisplayIdentity(string? gdiDeviceName)
    {
        string fallbackPath = (gdiDeviceName ?? string.Empty).Trim();
        if (fallbackPath.Length == 0) return (string.Empty, string.Empty);

        try
        {
            var monitor = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            if (NativeMethods.EnumDisplayDevicesW(gdiDeviceName, 0, ref monitor, 0))
            {
                string id = (monitor.DeviceID ?? string.Empty).Trim();
                string path = id.Length > 0 ? id : fallbackPath;
                return (path, NormalizeFriendly(monitor.DeviceString, id));
            }

            // No monitor child: fall back to the adapter entry's description and keep the GDI name as identity.
            var adapter = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            for (uint i = 0; NativeMethods.EnumDisplayDevicesW(null, i, ref adapter, 0); i++)
            {
                if (string.Equals(adapter.DeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                    return (fallbackPath, NormalizeFriendly(adapter.DeviceString, string.Empty));
                adapter = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Keep the GDI name so the monitor is still identified within this session.
        }
        return (fallbackPath, string.Empty);
    }

    private static string NormalizeFriendly(string? deviceString, string? deviceId)
    {
        string name = (deviceString ?? string.Empty).Trim();
        if (name.Length > 0 && !name.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase))
            return name;

        // "MONITOR\DEL41A1\{...}\0004" -> "DEL41A1" (manufacturer/product code) is more useful than "Generic PnP Monitor".
        string[] parts = (deviceId ?? string.Empty).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Equals("MONITOR", StringComparison.OrdinalIgnoreCase))
            return parts[1];
        return name;
    }

    /// <summary>Returns the monitor at index, falling back to primary when out of range.</summary>
    public MonitorInfo GetMonitor(int index)
    {
        var all = GetMonitors();
        return (uint)index < (uint)all.Count ? all[index] : all[0];
    }

    /// <summary>Reads effective DPI; falls back to 96 (scale 1.0) when the API is unavailable.</summary>
    private static double GetDpiScale(IntPtr hMonitor)
    {
        try
        {
            int hr = NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _);
            if (hr == 0 && dpiX > 0) return dpiX / BaseDpi;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // shcore is missing or too old for GetDpiForMonitor; use the default scale.
        }
        return 1.0;
    }

    /// <summary>Used when enumeration yields nothing (e.g. no interactive desktop).</summary>
    private static MonitorInfo FallbackMonitor()
    {
        int w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
        int h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        if (w <= 0) w = 1920;
        if (h <= 0) h = 1080;
        return new MonitorInfo(0, true, 0, 0, w, h, 0, 0, w, h, 1.0);
    }
}
