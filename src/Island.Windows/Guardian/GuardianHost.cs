using System.Diagnostics;
using System.Globalization;
using Island.Windows.Focus;
using Island.Windows.Pomodoro;

namespace Island.Windows.Guardian;

/// <summary>
/// The hidden guardian mode of the island executable: <c>DynamicIsland.exe --guardian &lt;parentPid&gt; &lt;stateFile&gt;</c>.
/// It is processed by <c>App.OnStartup</c> before any UI, logging or dependency injection, so it never opens a window.
/// <para>
/// Every <see cref="GuardianPolicy.PollInterval"/> it stats the live Angry state and only reads and parses it when
/// the file changed. When the island process is gone and the
/// session is still running, it (a) reopens the island and (b) meanwhile minimizes browsers on blocked sites itself,
/// using only the window title (no UI Automation). It exits when the state says inactive or the session end passed.
/// If the guardian is killed too, only SysGuard remains as a second line of defense.
/// </para>
/// </summary>
public static class GuardianHost
{
    private static readonly GuardianLog Log = new();

    /// <summary>True when the process was started in guardian mode.</summary>
    public static bool IsGuardianInvocation(IReadOnlyList<string> args) => GuardianPolicy.IsInvocation(args);

    /// <summary>Runs the guardian until the session ends and returns the process exit code. Blocks the caller.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        if (!GuardianPolicy.TryParseArguments(args, out int parentPid, out string statePath))
        {
            Log.Write("invalid arguments; usage: --guardian <parentPid> <stateFile>");
            return 2;
        }

        using var mutex = new Mutex(initiallyOwned: false, AngryGuardianLauncher.MutexName);
        bool ownsMutex;
        try
        {
            ownsMutex = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // The previous guardian was killed: this process takes over the role.
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            Log.Write("another guardian already runs for this session; duplicate exiting");
            return 0;
        }

        try
        {
            Log.Write($"guardian started (island pid {parentPid}, state {statePath})");
            return Poll(parentPid, statePath);
        }
        catch (Exception ex)
        {
            Log.Write("guardian failed: " + ex);
            return 1;
        }
        finally
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
    }

    private static int Poll(int parentPid, string statePath)
    {
        var store = new AngryLiveStateStore(statePath);
        using var titleGuard = new GuardianTitleGuard();
        int islandPid = parentPid;
        int exitLoggedPid = 0;
        // Handle mantido aberto da ilha vigiada: sem ele, o objeto do processo some junto com a
        // morte e o exit code vira ilegível (GetProcessById por pid lançava ArgumentException).
        Process? watchedProcess = OpenWatchedProcess(islandPid);
        int missingReads = 0;
        DateTimeOffset relaunchNotBefore = DateTimeOffset.MinValue;

        while (true)
        {
            // stat first: the file only changes every 15 s or on a structural change, so parsing once per change
            // instead of on every 2 s poll keeps the guardian cheap.
            AngryLiveState? state = store.ReadIfChanged();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (state is null)
            {
                // Atomic writes never leave a gap; unreadable for three polls means there is nothing to guard.
                if (++missingReads >= GuardianPolicy.MissingStateTolerance)
                {
                    Log.Write("live state unreadable; exiting");
                    return 0;
                }
            }
            else
            {
                missingReads = 0;
                if (GuardianPolicy.ShouldExit(state, now))
                {
                    Log.Write(state.Active ? "Angry session ended; exiting" : "Angry session inactive; exiting");
                    return 0;
                }
            }

            bool islandAlive = GuardianPolicy.IsProcessAlive(islandPid);
            if (islandAlive)
            {
                // The island is running and applies its own guard (including UI Automation); ours is redundant.
                titleGuard.SetMode(SiteGuardMode.Off);
            }
            else if (state is not null)
            {
                titleGuard.SetMode(GuardianPolicy.TitleGuardMode(state, now));
                titleGuard.EvaluateForeground();

                if (islandPid != exitLoggedPid)
                {
                    exitLoggedPid = islandPid;
                    LogIslandExitCode(watchedProcess, islandPid);
                }

                if (GuardianPolicy.ShouldRelaunch(state, now) && now >= relaunchNotBefore)
                {
                    Process? launched = RelaunchIsland();
                    if (launched is not null)
                    {
                        watchedProcess?.Dispose();
                        watchedProcess = launched;
                        islandPid = launched.Id;
                    }
                    else
                    {
                        relaunchNotBefore = now + GuardianPolicy.RelaunchRetry;
                    }
                }
            }

            Thread.Sleep(GuardianPolicy.PollInterval);
        }
    }

    /// <summary>
    /// Registra o código de saída da ilha morta, uma vez por pid: 0 = saída limpa (Shutdown/Environment.Exit);
    /// 1 = TerminateProcess típico de ferramenta externa; 0xE0434352 (−532462766) = exceção .NET não tratada;
    /// 0xC0000005 = access violation nativo. Indisponível quando o pid já foi reciclado ou o processo sumiu.
    /// </summary>
    private static void LogIslandExitCode(Process? watched, int pid)
    {
        if (watched is not null && TryGetExitCode(watched, out int watchedCode))
        {
            Log.Write($"island pid {pid} exited with code 0x{watchedCode:X8} ({watchedCode})");
            return;
        }

        Process? fallback = null;
        try
        {
            fallback = watched ?? OpenWatchedProcess(pid);
            if (fallback is null)
            {
                Log.Write($"island pid {pid} gone; exit code unavailable (no handle)");
                return;
            }

            if (TryGetExitCode(fallback, out int code))
                Log.Write($"island pid {pid} exited with code 0x{code:X8} ({code})");
            else
                Log.Write($"island pid {pid} gone; exit code unavailable");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Write($"island pid {pid} gone; exit code unavailable ({ex.GetType().Name})");
        }
        finally
        {
            if (!ReferenceEquals(fallback, watched)) fallback?.Dispose();
        }
    }

    /// <summary>
    /// Lê o código de saída de um processo já encerrado. O objeto <see cref="Process"/> só conhece o
    /// código depois de um <see cref="Process.WaitForExit()"/> nele mesmo — ler <see cref="Process.ExitCode"/>
    /// direto lançava InvalidOperationException mesmo com o handle válido (morte de 2026-12-10 11:01).
    /// Por isso: WaitForExit(0) primeiro; se ainda assim falhar, GetExitCodeProcess pelo handle cru.
    /// STILL_ACTIVE (259) significa "ainda rodando" (pid reciclado) e conta como indisponível.
    /// </summary>
    internal static bool TryGetExitCode(Process process, out int code)
    {
        code = 0;
        try
        {
            process.WaitForExit(0);
            code = process.ExitCode;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }

        try
        {
            if (GetExitCodeProcess(process.Handle, out uint raw) && raw != 259)
            {
                code = unchecked((int)raw);
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }

        return false;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    /// <summary>Abre (sem dispor na chamada) um handle para o pid; null quando o processo não existe mais.</summary>
    private static Process? OpenWatchedProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Starts the island again (the same executable, no guardian arguments). Returns the started
    /// process — handle SEMPRE aberto, para o chamador ler o exit code quando ela morrer — ou null.</summary>
    private static Process? RelaunchIsland()
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            Log.Write("cannot reopen the island: executable path not found (" + executable + ")");
            return null;
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };

        try
        {
            Process? process = Process.Start(startInfo);
            if (process is null)
            {
                Log.Write("cannot reopen the island: Process.Start returned null");
                return null;
            }

            Log.Write($"island killed during Angry: reopened (pid {process.Id.ToString(CultureInfo.InvariantCulture)})");
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Log.Write("cannot reopen the island: " + ex.Message);
            return null;
        }
    }
}
