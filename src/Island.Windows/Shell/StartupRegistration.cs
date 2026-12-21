using Microsoft.Extensions.Logging;

namespace Island.Windows.Shell;

/// <summary>
/// Makes the real Run key match the saved StartWithWindows setting at startup: the key may have been
/// removed (msconfig, another tool) or point at an old install folder after the app was moved.
/// All I/O goes through injected delegates so it can be tested without touching the registry.
/// </summary>
public sealed class StartupRegistrationReconciler(
    Func<string?> readCommand,
    Action<bool> setEnabled,
    Func<string?> processPath,
    ILogger? log = null)
{
    /// <summary>Reconciler wired to the real HKCU Run key and the current process path.</summary>
    public static StartupRegistrationReconciler Real(ILogger? log = null) =>
        new(StartupRegistration.GetRegisteredCommand, StartupRegistration.Set, () => Environment.ProcessPath, log);

    /// <summary>
    /// Re-applies or removes the startup entry when it differs from <paramref name="shouldStartWithWindows"/>.
    /// Returns true when the registry was changed. Never throws.
    /// </summary>
    public bool Reconcile(bool shouldStartWithWindows)
    {
        try
        {
            string? current = readCommand();
            if (!shouldStartWithWindows)
            {
                if (string.IsNullOrEmpty(current)) return false;
                setEnabled(false);
                log?.LogInformation("Startup registration removed: the setting is off");
                return true;
            }

            string? exe = processPath();
            if (string.IsNullOrWhiteSpace(exe))
            {
                log?.LogWarning("Startup registration skipped: the process path is unavailable");
                return false;
            }

            string expected = $"\"{exe}\"";
            if (string.Equals(current, expected, StringComparison.OrdinalIgnoreCase)) return false;

            setEnabled(true);
            log?.LogInformation("Startup registration reconciled to {Path}", exe);
            return true;
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Reconciling the startup registration failed");
            return false;
        }
    }
}
