using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Guardian;

/// <summary>
/// Manages the headless keep-alive companion (<c>DynamicIsland.exe --keepalive &lt;pid&gt; &lt;stopFile&gt;</c>) from
/// the main island process. Mutual supervision: the main app restarts the companion if it is killed, and the companion
/// restarts the main app if it is killed. Clean exits (update, elevated handoff, Windows shutdown) call
/// <see cref="StopForExit"/> so the companion exits without fighting them.
/// </summary>
public sealed class KeepAliveLauncher : IDisposable
{
    /// <summary>Per-user-session mutex name shared by the launcher and <see cref="KeepAliveHost"/>.</summary>
    public const string MutexName = @"Local\DynamicIsland.KeepAlive";

    private readonly string _stopFilePath;
    private readonly ILogger? _log;
    private readonly object _gate = new();
    private Process? _process;
    private System.Threading.Timer? _watchTimer;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private bool _stopped;
    private bool _disposed;

    public KeepAliveLauncher(string stopFilePath, ILogger? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stopFilePath);
        _stopFilePath = Path.GetFullPath(stopFilePath);
        _log = log;
    }

    /// <summary>Starts the companion and the periodic self-check timer. Idempotent.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _stopped = false;
            ClearStopSentinel();
            EnsureRunningLocked();
            _watchTimer ??= new System.Threading.Timer(OnWatchTick, null,
                KeepAlivePolicy.WatchInterval, KeepAlivePolicy.WatchInterval);
        }
    }

    /// <summary>Re-enables the companion after a cancelled/failed update or handoff.</summary>
    public void Resume() => Start();

    /// <summary>Signals an intentional shutdown/update so the companion exits cleanly and does not relaunch the island.</summary>
    public void StopForExit()
    {
        lock (_gate)
        {
            _stopped = true;
            WriteStopSentinel();
            _watchTimer?.Dispose();
            _watchTimer = null;
            StopProcessLocked();
        }
    }

    private void OnWatchTick(object? state)
    {
        lock (_gate)
        {
            if (_disposed || _stopped) return;
            EnsureRunningLocked();
        }
    }

    private void EnsureRunningLocked()
    {
        if (IsRunning()) return;
        if (_process is not null && !HasExited(_process)) return;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _lastAttempt < KeepAlivePolicy.RelaunchRetry) return;
        _lastAttempt = now;

        _process?.Dispose();
        _process = StartCompanion();
    }

    private Process? StartCompanion()
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return null;

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        startInfo.ArgumentList.Add("--keepalive");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(_stopFilePath);

        try
        {
            Process? process = Process.Start(startInfo);
            _log?.LogInformation("Keep-alive companion started (pid {Pid})", process?.Id);
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _log?.LogWarning(ex, "Could not start the keep-alive companion");
            return null;
        }
    }

    private void StopProcessLocked()
    {
        if (_process is null) return;
        try
        {
            if (!HasExited(_process)) _process.Kill(entireProcessTree: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log?.LogDebug(ex, "Could not stop the keep-alive companion");
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    private void WriteStopSentinel()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stopFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_stopFilePath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.LogDebug(ex, "Could not write keep-alive stop sentinel");
        }
    }

    private void ClearStopSentinel()
    {
        try
        {
            if (File.Exists(_stopFilePath)) File.Delete(_stopFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogDebug(ex, "Could not clear keep-alive stop sentinel");
        }
    }

    private static bool IsRunning()
    {
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, MutexName);
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired) return true;
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return true;
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _watchTimer?.Dispose();
            _watchTimer = null;
        }
    }
}
