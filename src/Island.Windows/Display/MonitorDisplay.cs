using System.Text;

namespace Island.Windows.Display;

/// <summary>Builds the display labels shown in the monitor picker.</summary>
public static class MonitorDisplay
{
    /// <summary>
    /// One label per monitor: index, primary marker, resolution, optional friendly name, and a short
    /// identifier derived from the stable device path so twin panels of the same model stay distinguishable
    /// (e.g. "Monitor 2 - 2560x1440 · DELL U2720Q (#0004)").
    /// </summary>
    public static IReadOnlyList<string> FormatNames(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) return Array.Empty<string>();

        var result = new string[monitors.Count];
        for (int i = 0; i < monitors.Count; i++)
            result[i] = FormatName(monitors[i]);
        return result;
    }

    public static string FormatName(MonitorInfo monitor)
    {
        var builder = new StringBuilder();
        builder.Append("Monitor ").Append(monitor.Index + 1);
        if (monitor.IsPrimary) builder.Append(" (principal)");
        builder.Append(" - ").Append(monitor.Width).Append('x').Append(monitor.Height);

        string friendly = (monitor.FriendlyName ?? string.Empty).Trim();
        if (friendly.Length > 0) builder.Append(" \u00B7 ").Append(friendly);

        string suffix = ShortIdentifier(monitor.DevicePath);
        if (suffix.Length > 0) builder.Append(" (#").Append(suffix).Append(')');
        return builder.ToString();
    }

    /// <summary>Last non-empty segment of the device path: "MONITOR\DEL41A1\{...}\0004" -> "0004", "\\.\DISPLAY2" -> "DISPLAY2".</summary>
    public static string ShortIdentifier(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath)) return string.Empty;
        string[] parts = devicePath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : string.Empty;
    }
}
