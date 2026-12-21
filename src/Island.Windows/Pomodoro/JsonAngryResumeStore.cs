using System.Text.Json;
using System.Text.Json.Serialization;
using Island.Core.Pomodoro;
using Island.Windows.Storage;

namespace Island.Windows.Pomodoro;

/// <summary>
/// Carries an Angry session across an app restart, such as an update. The old process saves it just before the new
/// one launches, and the new process takes it once at startup. The file is removed on every take, so it is used once;
/// a malformed or inconsistent file is moved aside to <c>.bad</c> instead of being deleted.
/// </summary>
public sealed class JsonAngryResumeStore(string path)
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>Writes the session. Returns false when the file could not be written.</summary>
    public bool TrySave(AngryResumeState state, DateTimeOffset savedAt)
    {
        try
        {
            AtomicJsonFile.Write(path, new StoreFile { SavedAt = savedAt, State = state }, Options);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Could not save the Angry session: {0}", ex);
            return false;
        }
    }

    /// <summary>
    /// Reads the saved session and removes the file. Returns null when there is none, when it was saved more than
    /// <paramref name="maxAge"/> before <paramref name="now"/>, or when the file is unreadable. A malformed or
    /// inconsistent file is moved aside to <c>.bad</c> instead of being deleted, so its data can still be inspected.
    /// A <c>SavedAt</c> in the future (the wall clock moved backwards between the save and the restart) is treated as
    /// fresh and the session is restored, never dropped: clock skew must not lose a running Angry session.
    /// </summary>
    public AngryResumeState? Take(DateTimeOffset now, TimeSpan maxAge)
    {
        StoreFile? file;
        try
        {
            if (!File.Exists(path)) return null;
            file = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path), Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            System.Diagnostics.Trace.TraceError("Invalid Angry session file: {0}", ex);
            Quarantine();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable right now (sharing violation, permissions): keep the file for a later attempt instead of deleting it.
            System.Diagnostics.Trace.TraceError("Could not read the Angry session: {0}", ex);
            return null;
        }

        if (file?.State is null || file.SavedAt == default || !AngryLiveState.IsConsistent(file.State.Timer))
        {
            System.Diagnostics.Trace.TraceError("The Angry session file is missing data or inconsistent; moving it aside");
            Quarantine();
            return null;
        }

        TimeSpan age = now - file.SavedAt;
        if (age > maxAge)
        {
            Discard();
            return null;
        }

        // age < 0 means the file was saved by a clock that now reads earlier (clock skew): restore it as fresh.
        Discard();
        return file.State;
    }

    private void Quarantine()
    {
        try { AtomicJsonFile.Quarantine(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Could not quarantine the Angry session file: {0}", ex);
        }
    }

    private void Discard()
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed class StoreFile
    {
        public DateTimeOffset SavedAt { get; set; }
        public AngryResumeState? State { get; set; }
    }
}
