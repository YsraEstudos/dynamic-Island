using Island.Core.Focus;

namespace Island.Windows.Focus;

/// <summary>Cheap file identity used to skip re-reading and re-parsing unchanged browser files.</summary>
internal readonly record struct FileStamp(long Length, long LastWriteTimeUtcTicks);

/// <summary>
/// Reads only the required browser profiles, caching each file by its <paramref name="stat"/> stamp
/// (length + last-write time). Unchanged files are neither reopened nor re-parsed.
/// </summary>
internal sealed class CachedBrowserProfileReader(
    IReadOnlyList<(string Browser, string UserDataDirectory)> browsers,
    Func<string, FileStamp?> stat,
    Func<string, string?> readFile)
{
    private readonly Dictionary<string, (FileStamp Stamp, string Content)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FileStamp Stamp, IReadOnlyList<(string Directory, string Name)> Profiles)> _localStates =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BrowserProfile> Read(IReadOnlyList<(string Browser, string Directory)> required)
    {
        var requiredByBrowser = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string browser, string directory) in required)
        {
            if (!requiredByBrowser.TryGetValue(browser, out List<string>? directories))
                requiredByBrowser[browser] = directories = new List<string>();
            if (!directories.Contains(directory, StringComparer.OrdinalIgnoreCase)) directories.Add(directory);
        }

        var profiles = new List<BrowserProfile>();
        foreach ((string browser, string userDataDirectory) in browsers)
        {
            if (!requiredByBrowser.TryGetValue(browser, out List<string>? needed)) continue;

            IReadOnlyList<(string Directory, string Name)> listed = ProfilesCached(browser, userDataDirectory);
            foreach ((string directory, string name) in listed)
            {
                string profileDirectory = Path.Combine(userDataDirectory, directory);
                if (!Directory.Exists(profileDirectory)) continue;

                bool isRequired = needed.Contains(directory, StringComparer.OrdinalIgnoreCase);
                string? secure = isRequired ? ReadFileCached(Path.Combine(profileDirectory, "Secure Preferences")) : null;
                string? prefs = isRequired ? ReadFileCached(Path.Combine(profileDirectory, "Preferences")) : null;
                profiles.Add(new BrowserProfile(browser, directory, name, secure, prefs));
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

        string? json = ReadFileCached(path, stamp);
        if (json is null)
        {
            _localStates.Remove(browser);
            return [];
        }

        var parsed = BrowserProfileReader.ProfilesIn(json).ToArray();
        _localStates[browser] = (stamp.Value, parsed);
        return parsed;
    }

    private string? ReadFileCached(string path)
    {
        FileStamp? stamp = stat(path);
        if (stamp is null)
        {
            _files.Remove(path);
            return null;
        }
        return ReadFileCached(path, stamp);
    }

    private string? ReadFileCached(string path, FileStamp? stamp)
    {
        if (stamp is null)
        {
            _files.Remove(path);
            return null;
        }
        if (_files.TryGetValue(path, out var cached) && cached.Stamp == stamp.Value)
            return cached.Content;

        string? content = readFile(path);
        if (content is null)
        {
            _files.Remove(path);
            return null;
        }
        _files[path] = (stamp.Value, content);
        return content;
    }
}
