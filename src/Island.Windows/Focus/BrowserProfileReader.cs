using System.Text.Json;
using Island.Core.Focus;

namespace Island.Windows.Focus;

/// <summary>
/// Lists the Edge and Chrome profiles of this Windows user and reads their preferences files. The profile list comes
/// from each browser's <c>Local State</c> (<c>profile.info_cache</c>), the same list its profile picker shows.
/// </summary>
public static class BrowserProfileReader
{
    public static IReadOnlyList<(string Browser, string UserDataDirectory)> DefaultBrowsers
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return
            [
                ("Edge", Path.Combine(local, "Microsoft", "Edge", "User Data")),
                ("Chrome", Path.Combine(local, "Google", "Chrome", "User Data")),
            ];
        }
    }

    public static IReadOnlyList<BrowserProfile> ReadAll() => ReadAll(DefaultBrowsers);

    public static IReadOnlyList<BrowserProfile> ReadAll(IEnumerable<(string Browser, string UserDataDirectory)> browsers)
    {
        var profiles = new List<BrowserProfile>();
        foreach ((string browser, string userData) in browsers) profiles.AddRange(Read(browser, userData));
        return profiles;
    }

    /// <summary>Profiles of one browser; empty when the browser was never used (no Local State).</summary>
    public static IReadOnlyList<BrowserProfile> Read(string browser, string userDataDirectory)
    {
        string? localState = ReadShared(Path.Combine(userDataDirectory, "Local State"));
        if (localState is null) return [];

        var profiles = new List<BrowserProfile>();
        foreach ((string directory, string name) in ProfilesIn(localState))
        {
            string profileDirectory = Path.Combine(userDataDirectory, directory);
            if (!Directory.Exists(profileDirectory)) continue;
            profiles.Add(new BrowserProfile(
                browser,
                directory,
                name,
                ReadShared(Path.Combine(profileDirectory, "Secure Preferences")),
                ReadShared(Path.Combine(profileDirectory, "Preferences"))));
        }

        return profiles;
    }

    internal static IEnumerable<(string Directory, string Name)> ProfilesIn(string localStateJson)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(localStateJson); }
        catch (JsonException) { yield break; }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("profile", out JsonElement profile)
                || profile.ValueKind != JsonValueKind.Object
                || !profile.TryGetProperty("info_cache", out JsonElement cache)
                || cache.ValueKind != JsonValueKind.Object)
            {
                yield break;
            }

            foreach (JsonProperty entry in cache.EnumerateObject())
            {
                // Only plain profile folders: never a path that could step outside User Data.
                if (entry.Name.Length == 0 || entry.Name.IndexOfAny(['\\', '/', ':']) >= 0 || entry.Name.Contains("..", StringComparison.Ordinal))
                    continue;
                string name = entry.Value.ValueKind == JsonValueKind.Object
                    && entry.Value.TryGetProperty("name", out JsonElement display)
                    && display.ValueKind == JsonValueKind.String
                    && display.GetString() is { Length: > 0 } text
                        ? text
                        : entry.Name;
                yield return (entry.Name, name);
            }
        }
    }

    /// <summary>Reads a file the browser may be writing right now; null when it is missing or locked.</summary>
    internal static string? ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static FileStamp? GetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static CachedBrowserProfileReader CreateCachedReader() =>
        new(DefaultBrowsers, GetFileStamp, ReadShared);
}
