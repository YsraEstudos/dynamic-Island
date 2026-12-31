using System.Diagnostics;

namespace Island.Windows.Guardian;

/// <summary>
/// Pure decisions for the always-on headless keep-alive companion (<c>DynamicIsland.exe --keepalive &lt;parentPid&gt; &lt;stopFile&gt;</c>).
/// Unlike <see cref="GuardianPolicy"/> (which guards Angry sessions and browser titles), this mode never blocks sites
/// and never activates Angry mode: it simply reopens the island if killed outside an intentional shutdown or update.
/// </summary>
public static class KeepAlivePolicy
{
    /// <summary>How often the companion checks the main island process.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>How often the main island verifies that its companion is still alive.</summary>
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(2);

    /// <summary>Minimum gap between relaunch attempts, so a failing start cannot spin.</summary>
    public static readonly TimeSpan RelaunchRetry = TimeSpan.FromSeconds(3);

    /// <summary>Invocation: <c>DynamicIsland.exe --keepalive &lt;parentPid&gt; &lt;stopFile&gt;</c>.</summary>
    public static bool IsInvocation(IReadOnlyList<string> args) =>
        args.Count >= 3 && string.Equals(args[0], "--keepalive", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses <c>--keepalive &lt;parentPid&gt; &lt;stopFile&gt;</c>. The stop path is normalized to absolute.</summary>
    public static bool TryParseArguments(IReadOnlyList<string> args, out int parentPid, out string stopFilePath)
    {
        parentPid = 0;
        stopFilePath = string.Empty;
        if (!IsInvocation(args)) return false;
        if (!int.TryParse(args[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out parentPid) || parentPid <= 0)
        {
            parentPid = 0;
            return false;
        }
        if (string.IsNullOrWhiteSpace(args[2])) return false;

        try { stopFilePath = Path.GetFullPath(args[2]); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return true;
    }

    /// <summary>True when the main process should be relaunched (not alive and no intentional stop sentinel exists).</summary>
    public static bool ShouldRelaunch(bool parentAlive, bool stopRequested) => !parentAlive && !stopRequested;

    /// <summary>True when the companion should exit cleanly because an intentional shutdown/update wrote the stop sentinel.</summary>
    public static bool ShouldExit(bool stopRequested) => stopRequested;

    /// <summary>True when a PID currently maps to a running process.</summary>
    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
