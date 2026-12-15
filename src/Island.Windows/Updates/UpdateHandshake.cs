namespace Island.Windows.Updates;

/// <summary>What the update script reports about an install that did not go through.</summary>
/// <param name="Kind"><c>rolled-back</c> (the new files were removed and the previous version restored) or
/// <c>failed</c> (nothing was changed, for example the backup could not be made).</param>
/// <param name="Tag">Release tag that was being installed.</param>
/// <param name="Reason">The script's own explanation, as logged.</param>
public sealed record UpdateOutcome(string Kind, string Tag, string Reason)
{
    public bool RolledBack => Kind == UpdateHandshake.RolledBack;
}

/// <summary>
/// Files shared between the update script and the app, in %LocalAppData%\DynamicIsland\update-state (outside the
/// updates folder, which <see cref="GitHubUpdateService.CleanUp"/> empties):
/// <list type="bullet">
/// <item><c>pending.txt</c>: written by the script before it starts the new version, with that version.</item>
/// <item><c>confirmed.txt</c>: written by the new version once its startup finished (<see cref="ConfirmStartup"/>). Without it
/// in time, the script restores the previous version.</item>
/// <item><c>result.txt</c>: <c>kind|tag|reason</c> when an install was rolled back or not done, read once by the next start.</item>
/// </list>
/// The confirmation is the contract between versions: a version that stops calling <see cref="ConfirmStartup"/> would be
/// rolled back by the script of the version before it.
/// </summary>
public sealed class UpdateHandshake(string? directory = null)
{
    public const string RolledBack = "rolled-back";
    public const string Failed = "failed";

    /// <summary>%LocalAppData%\DynamicIsland\update-state</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "update-state");

    public string Directory { get; } = directory ?? DefaultDirectory;
    public string PendingPath => Path.Combine(Directory, "pending.txt");
    public string ConfirmedPath => Path.Combine(Directory, "confirmed.txt");
    public string ResultPath => Path.Combine(Directory, "result.txt");

    /// <summary>
    /// Called when startup finished. If the update script is waiting for this version, tells it the version opens.
    /// Returns true when a confirmation was written. Never throws: a failure here only means the script rolls back.
    /// </summary>
    public bool ConfirmStartup(Version running)
    {
        try
        {
            if (!File.Exists(PendingPath)) return false;
            if (!UpdateRules.TryParseTag(File.ReadAllText(PendingPath).Trim(), out Version expected)
                || expected != UpdateRules.Normalize(running)) return false;

            File.WriteAllText(ConfirmedPath, UpdateRules.Normalize(running).ToString());
            File.Delete(PendingPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Reads and removes the result of the last install, if the script left one. Null when there is none.</summary>
    public UpdateOutcome? TakeOutcome()
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            string text = File.ReadAllText(ResultPath).Trim();
            File.Delete(ResultPath);
            return Parse(text);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static UpdateOutcome? Parse(string text)
    {
        string[] parts = text.Split('|', 3);
        if (parts.Length < 2 || parts[0] is not (RolledBack or Failed)) return null;
        return new UpdateOutcome(parts[0], parts[1], parts.Length == 3 ? parts[2].Trim() : "");
    }
}
