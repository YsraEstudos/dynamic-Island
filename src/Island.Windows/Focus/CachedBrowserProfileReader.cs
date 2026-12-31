using System.Text.Json;
using Island.Core.Focus;

namespace Island.Windows.Focus;

/// <summary>Cheap file identity used to skip re-reading and re-parsing unchanged browser files.</summary>
internal readonly record struct FileStamp(long Length, long LastWriteTimeUtcTicks);

/// <summary>Stamped profile snapshot: carries file stamps and compact JSON summaries (never retaining full multi-MB files).</summary>
internal readonly record struct StampedBrowserProfile(
    string Browser,
    string Directory,
    string DisplayName,
    FileStamp? SecureStamp,
    FileStamp? PrefsStamp,
    string? SecurePreferencesJson,
    string? PreferencesJson,
    bool Changed);

/// <summary>
/// Reads only the required browser profiles, caching each file by its <see cref="FileStamp"/>
/// (length + last-write time). Only the tiny compacted projection needed for inspection is retained
/// in memory, so unchanged files are neither reopened nor retained in full.
/// </summary>
internal sealed class CachedBrowserProfileReader(
    IReadOnlyList<(string Browser, string UserDataDirectory)> browsers,
    Func<string, FileStamp?> stat,
    Func<string, string?> readFile,
    Func<string, string>? compact = null)
{
    private readonly Dictionary<string, (FileStamp Stamp, string CompactContent)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FileStamp Stamp, IReadOnlyList<(string Directory, string Name)> Profiles)> _localStates =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BrowserProfile> Read(IReadOnlyList<(string Browser, string Directory)> required)
    {
        var stamped = ReadStamped(required);
        var profiles = new List<BrowserProfile>(stamped.Count);
        foreach (var entry in stamped)
        {
            profiles.Add(new BrowserProfile(
                entry.Browser, entry.Directory, entry.DisplayName,
                entry.SecurePreferencesJson, entry.PreferencesJson));
        }
        return profiles;
    }

    public IReadOnlyList<StampedBrowserProfile> ReadStamped(IReadOnlyList<(string Browser, string Directory)> required)
    {
        var requiredByBrowser = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string browser, string directory) in required)
        {
            if (!requiredByBrowser.TryGetValue(browser, out List<string>? directories))
                requiredByBrowser[browser] = directories = new List<string>();
            if (!directories.Contains(directory, StringComparer.OrdinalIgnoreCase)) directories.Add(directory);
        }

        var profiles = new List<StampedBrowserProfile>();
        foreach ((string browser, string userDataDirectory) in browsers)
        {
            if (!requiredByBrowser.TryGetValue(browser, out List<string>? needed)) continue;

            IReadOnlyList<(string Directory, string Name)> listed = ProfilesCached(browser, userDataDirectory);
            foreach ((string directory, string name) in listed)
            {
                string profileDirectory = Path.Combine(userDataDirectory, directory);
                if (!Directory.Exists(profileDirectory)) continue;

                bool isRequired = needed.Contains(directory, StringComparer.OrdinalIgnoreCase);
                if (!isRequired)
                {
                    profiles.Add(new StampedBrowserProfile(browser, directory, name, null, null, null, null, Changed: false));
                    continue;
                }

                string securePath = Path.Combine(profileDirectory, "Secure Preferences");
                string prefsPath = Path.Combine(profileDirectory, "Preferences");
                (FileStamp? secureStamp, string? secure, bool secureChanged) = ReadFileCached(securePath);
                (FileStamp? prefsStamp, string? prefs, bool prefsChanged) = ReadFileCached(prefsPath);

                profiles.Add(new StampedBrowserProfile(
                    browser, directory, name,
                    secureStamp, prefsStamp,
                    secure, prefs,
                    Changed: secureChanged || prefsChanged));
            }
        }
        return profiles;
    }

    private IReadOnlyList<(string Directory, string Name)> ProfilesCached(string browser, string userDataDirectory)
    {
        string path = Path.Combine(userDataDirectory, "Local State");
        FileStamp? stamp = stat(path);
        if (stamp is null)
        {
            _localStates.Remove(browser);
            return [];
        }
        if (_localStates.TryGetValue(browser, out var cached) && cached.Stamp == stamp.Value)
            return cached.Profiles;

        string? json = readFile(path);
        if (json is null)
        {
            _localStates.Remove(browser);
            return [];
        }

        var parsed = BrowserProfileReader.ProfilesIn(json).ToArray();
        _localStates[browser] = (stamp.Value, parsed);
        return parsed;
    }

    private (FileStamp? Stamp, string? Content, bool Changed) ReadFileCached(string path)
    {
        FileStamp? stamp = stat(path);
        if (stamp is null)
        {
            bool removed = _files.Remove(path);
            return (null, null, removed);
        }
        if (_files.TryGetValue(path, out var cached) && cached.Stamp == stamp.Value)
            return (stamp, cached.CompactContent, false);

        string? raw = readFile(path);
        if (raw is null)
        {
            bool removed = _files.Remove(path);
            return (null, null, removed);
        }

        string stored = compact is null ? raw : compact(raw);
        _files[path] = (stamp.Value, stored);
        return (stamp, stored, true);
    }

    /// <summary>
    /// Strips a browser preferences file down to only the guard extension entries so multi-MB JSON files
    /// are never kept resident in memory between watchdog polls. Unparseable inputs stay intact so the
    /// inspector preserves its "unknown / unreadable" behavior.
    /// </summary>
    internal static string CompactGuardPreferences(
        string json,
        Func<string, bool> isGuardPath,
        IReadOnlyCollection<string> guardIds)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;

        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { return string.Empty; }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("extensions", out JsonElement extensions)
                || extensions.ValueKind != JsonValueKind.Object
                || !extensions.TryGetProperty("settings", out JsonElement settings)
                || settings.ValueKind != JsonValueKind.Object)
            {
                return "{}";
            }

            List<(string Name, JsonElement Value)>? matches = null;
            foreach (JsonProperty entry in settings.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                bool matched = guardIds.Contains(entry.Name, StringComparer.Ordinal)
                    || (entry.Value.TryGetProperty("path", out JsonElement path)
                        && path.ValueKind == JsonValueKind.String
                        && path.GetString() is { Length: > 0 } text
                        && isGuardPath(text));
                if (!matched) continue;
                matches ??= [];
                matches.Add((entry.Name, entry.Value));
            }

            if (matches is null) return "{}";

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("extensions");
                writer.WriteStartObject("settings");
                foreach ((string name, JsonElement value) in matches)
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}
