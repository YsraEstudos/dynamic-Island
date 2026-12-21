using Island.Core.Configuration;

namespace Island.Windows.Display;

/// <summary>
/// Pure placement math for the island overlay: which monitor a point belongs to, whether a saved
/// custom position may be honoured, and where the window sits for each placement.
/// All monitor rectangles are physical pixels (see <see cref="MonitorInfo"/>); results are DIPs for the window.
/// </summary>
public static class IslandPlacement
{
    /// <summary>Dock thresholds in DIP (scaled by the monitor's DPI). Leaving an edge needs a longer move than entering it.</summary>
    public const double DockEnterDip = 48.0;
    public const double DockLeaveDip = 96.0;
    public const double DockMarginDip = 8.0;

    /// <summary>The monitor the settings choose (an index into <paramref name="monitors"/>), falling back to the first (primary) when out of range or the list is empty.</summary>
    public static MonitorInfo ChosenMonitor(IReadOnlyList<MonitorInfo> monitors, int monitorIndex)
    {
        if (monitors.Count == 0)
            return new MonitorInfo(0, true, 0, 0, 1920, 1080, 0, 0, 1920, 1080, 1.0);
        return (uint)monitorIndex < (uint)monitors.Count ? monitors[monitorIndex] : monitors[0];
    }

    /// <summary>
    /// The monitor chosen by the saved stable identity (<see cref="IslandSettings.MonitorDevicePath"/>).
    /// When the saved monitor is gone, falls back explicitly to the primary; when no identity was saved yet
    /// (older settings), uses the legacy index and reports the device path to persist.
    /// </summary>
    public static MonitorResolution ResolveMonitor(IReadOnlyList<MonitorInfo> monitors, IslandSettings settings)
    {
        if (monitors.Count == 0)
            return new MonitorResolution(
                new MonitorInfo(0, true, 0, 0, 1920, 1080, 0, 0, 1920, 1080, 1.0),
                FellBackToPrimary: false,
                NeedsDevicePathMigration: false,
                DevicePathToPersist: string.Empty);

        string savedPath = (settings.MonitorDevicePath ?? string.Empty).Trim();
        if (savedPath.Length > 0)
        {
            foreach (MonitorInfo monitor in monitors)
            {
                string candidate = (monitor.DevicePath ?? string.Empty).Trim();
                if (candidate.Length > 0 && string.Equals(candidate, savedPath, StringComparison.OrdinalIgnoreCase))
                    return new MonitorResolution(monitor, FellBackToPrimary: false, NeedsDevicePathMigration: false, DevicePathToPersist: string.Empty);
            }

            // The saved panel is not attached anymore: say so instead of silently using whatever index now points at it.
            return new MonitorResolution(monitors[0], FellBackToPrimary: true, NeedsDevicePathMigration: false, DevicePathToPersist: string.Empty);
        }

        int index = settings.MonitorIndex;
        bool valid = (uint)index < (uint)monitors.Count;
        MonitorInfo chosen = valid ? monitors[index] : monitors[0];
        string identity = (chosen.DevicePath ?? string.Empty).Trim();
        return new MonitorResolution(
            chosen,
            FellBackToPrimary: !valid,
            NeedsDevicePathMigration: identity.Length > 0,
            DevicePathToPersist: identity);
    }

    /// <summary>The monitor chosen by <paramref name="settings"/>, resolving the saved device path with an explicit primary fallback.</summary>
    public static MonitorInfo ChosenMonitor(IReadOnlyList<MonitorInfo> monitors, IslandSettings settings)
        => ResolveMonitor(monitors, settings).Monitor;

    /// <summary>The monitor whose rectangle holds a physical point, or null when no monitor does.</summary>
    public static MonitorInfo? MonitorAt(IReadOnlyList<MonitorInfo> monitors, int x, int y)
    {
        foreach (MonitorInfo m in monitors)
            if (x >= m.X && x < m.X + m.Width && y >= m.Y && y < m.Y + m.Height) return m;
        return null;
    }

    /// <summary>The monitor whose rectangle holds a physical point, or the closest one when none does; null only when there are no monitors.</summary>
    public static MonitorInfo? NearestMonitor(IReadOnlyList<MonitorInfo> monitors, int x, int y)
    {
        MonitorInfo? closest = null;
        long closestDistance = long.MaxValue;
        foreach (MonitorInfo m in monitors)
        {
            if (x >= m.X && x < m.X + m.Width && y >= m.Y && y < m.Y + m.Height) return m;
            long dx = Math.Max(0, Math.Max(m.X - x, x - (m.X + m.Width - 1)));
            long dy = Math.Max(0, Math.Max(m.Y - y, y - (m.Y + m.Height - 1)));
            long distance = dx * dx + dy * dy;
            if (distance < closestDistance)
            {
                closestDistance = distance;
                closest = m;
            }
        }
        return closest;
    }

    /// <summary>
    /// A saved custom position (or dock) may be honoured only while its point sits on the chosen monitor.
    /// A position saved on another monitor — or on a monitor that no longer exists — would strand the island
    /// where the user is not looking, so it is treated as no custom position at all.
    /// </summary>
    public static bool CustomPositionUsable(IslandSettings settings, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!settings.UseCustomPosition) return false;
        MonitorInfo chosen = ChosenMonitor(monitors, settings);
        return MonitorAt(monitors, settings.PositionX, settings.PositionY) is { } at && at.Equals(chosen);
    }

    /// <summary>True when a saved custom position exists but must be discarded (wrong or vanished monitor).</summary>
    public static bool NeedsCustomReset(IslandSettings settings, IReadOnlyList<MonitorInfo> monitors)
        => settings.UseCustomPosition && !CustomPositionUsable(settings, monitors);

    /// <summary>The dock in force: the saved one only while its custom position is usable, otherwise none.</summary>
    public static DockEdge EffectiveDock(IslandSettings settings, IReadOnlyList<MonitorInfo> monitors)
        => CustomPositionUsable(settings, monitors) ? settings.Dock : DockEdge.None;

    /// <summary>The settings with any custom position/dock cleared; everything else (including the chosen monitor) is kept.</summary>
    public static IslandSettings WithoutCustomPosition(IslandSettings settings)
        => settings with { UseCustomPosition = false, Dock = DockEdge.None };

    /// <summary>Window position (DIP) for the island centred at the top of a monitor.</summary>
    public static (double LeftDip, double TopDip) TopCenter(MonitorInfo monitor, double windowWidthDip, double topMarginDip)
    {
        double scale = ScaleOf(monitor);
        double centreX = (monitor.X + monitor.Width / 2.0) / scale;
        return (centreX - windowWidthDip / 2.0, monitor.Y / scale + topMarginDip);
    }

    /// <summary>
    /// Window position (DIP) so the island's top-centre lands on a physical point, clamped so the shape stays
    /// inside the monitor. Also returns the clamped point (physical pixels) to save back.
    /// </summary>
    public static (double LeftDip, double TopDip, int CentreX, int TopY) PlaceAtPoint(
        int x, int y, MonitorInfo monitor, double windowWidthDip, double shapeWidthDip, double shapeHeightDip)
    {
        double scale = ScaleOf(monitor);
        double shapeWidth = shapeWidthDip * scale;
        double shapeHeight = shapeHeightDip * scale;

        double centreX = ClampRange(x, monitor.X + shapeWidth / 2.0, monitor.X + monitor.Width - shapeWidth / 2.0);
        double top = ClampRange(y, monitor.Y, monitor.Y + monitor.Height - shapeHeight);

        return (centreX / scale - windowWidthDip / 2.0, top / scale, (int)Math.Round(centreX), (int)Math.Round(top));
    }

    /// <summary>
    /// Window position (DIP) flush against a monitor edge, with the island centred vertically on a physical Y.
    /// The centre is clamped so the whole window stays on the monitor. Returns the clamped centre.
    /// </summary>
    public static (double LeftDip, double TopDip, int CentreY) PlaceDocked(
        int centreY, MonitorInfo monitor, DockEdge dock, double windowWidthDip, double windowHeightDip)
    {
        double scale = ScaleOf(monitor);
        double halfHeight = windowHeightDip / 2.0 * scale;
        double centre = ClampRange(centreY, monitor.Y + halfHeight, monitor.Y + monitor.Height - halfHeight);

        double left = dock == DockEdge.Right
            ? (monitor.X + monitor.Width) / scale - windowWidthDip - DockMarginDip
            : monitor.X / scale + DockMarginDip;
        return (left, centre / scale - windowHeightDip / 2.0, (int)Math.Round(centre));
    }

    /// <summary>
    /// The edge a pointer at a physical point docks to, or None. Only the monitor under the pointer counts.
    /// An edge is entered within <see cref="DockEnterDip"/> and left only beyond <see cref="DockLeaveDip"/>
    /// (while currently docked there), so the island does not flicker at the threshold.
    /// </summary>
    public static DockEdge DetectDock(double cursorX, double cursorY, MonitorInfo monitor, DockEdge currentDock)
    {
        bool onMonitor = cursorX >= monitor.X && cursorX < monitor.X + monitor.Width
            && cursorY >= monitor.Y && cursorY < monitor.Y + monitor.Height;
        if (!onMonitor) return DockEdge.None;

        double scale = ScaleOf(monitor);
        double leftLimit = (currentDock == DockEdge.Left ? DockLeaveDip : DockEnterDip) * scale;
        double rightLimit = (currentDock == DockEdge.Right ? DockLeaveDip : DockEnterDip) * scale;
        if (cursorX - monitor.X < leftLimit) return DockEdge.Left;
        if (monitor.X + monitor.Width - cursorX < rightLimit) return DockEdge.Right;
        return DockEdge.None;
    }

    /// <summary>Effective DPI scale of a monitor (guards a zero/unset value).</summary>
    public static double ScaleOf(MonitorInfo monitor) => monitor.DpiScale > 0.0 ? monitor.DpiScale : 1.0;

    public static double ClampRange(double value, double min, double max) =>
        max < min ? (min + max) / 2.0 : Math.Clamp(value, min, max);
}

/// <summary>Outcome of resolving the saved monitor identity against the current monitors.</summary>
public readonly record struct MonitorResolution(
    MonitorInfo Monitor,
    bool FellBackToPrimary,
    bool NeedsDevicePathMigration,
    string DevicePathToPersist);
