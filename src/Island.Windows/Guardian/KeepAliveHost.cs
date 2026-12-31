using System.Diagnostics;

namespace Island.Windows.Guardian;

/// <summary>
/// Headless companion mode of the island executable: <c>DynamicIsland.exe --keepalive &lt;parentPid&gt; &lt;stopFile&gt;</c>.
/// Handled in <c>App.OnStartup</c> before any UI, logging or DI, so it never creates a window or console and never
/// activates Angry mode or site blocking. Exits immediately when <c>stopFile</c> appears (clean shutdown / update /
/// Windows session end); otherwise reopens the island whenever it is killed externally (e.g. from Task Manager).
/// </summary>
public static class KeepAliveHost
{
    /// <summary>True when the process was started in keep-alive mode.</summary>
    public static bool IsKeepAliveInvocation(IReadOnlyList<string> args) => KeepAlivePolicy.IsInvocation(args);

    /// <summary>Runs the keep-alive loop until the stop sentinel appears, returning the process exit code.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        if (!KeepAlivePolicy.TryParseArguments(args, out int parentPid, out string stopFilePath))
            return 2;

        using var mutex = new Mutex(initiallyOwned: false, KeepAliveLauncher.MutexName);
        bool ownsMutex;
        try
        {
            ownsMutex = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // Previous companion died unexpectedly: take over.
            ownsMutex = true;
        }

        if (!ownsMutex) return 0;

        try
        {
            return Watch(parentPid, stopFilePath);
        }
        catch (Exception)
        {
            return 1;
        }
        finally
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
    }

    private static int Watch(int parentPid, string stopFilePath)
    {
        int islandPid = parentPid;
        DateTimeOffset relaunchNotBefore = DateTimeOffset.MinValue;

        while (true)
        {
            if (KeepAlivePolicy.ShouldExit(File.Exists(stopFilePath)))
                return 0;

            bool alive = KeepAlivePolicy.IsProcessAlive(islandPid);
            if (KeepAlivePolicy.ShouldRelaunch(alive, stopRequested: false))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (now >= relaunchNotBefore)
                {
                    int? newPid = RelaunchIsland();
                    if (newPid is { } pid)
                        islandPid = pid;
                    else
                        relaunchNotBefore = now + KeepAlivePolicy.RelaunchRetry;
                }
            }

            Thread.Sleep(KeepAlivePolicy.PollInterval);
        }
    }

    private static int? RelaunchIsland()
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return null;

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };

        try
        {
            using Process? process = Process.Start(startInfo);
            return process?.Id;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
