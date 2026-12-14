using System.Text.Json;

namespace Island.Core.Focus;

public enum GuardExtensionState
{
    Active,
    Disabled,
    Missing,
}

/// <summary>
/// One Chromium profile as read from disk: the text of its <c>Secure Preferences</c> and <c>Preferences</c>
/// files (null when the file does not exist or could not be read).
/// </summary>
public sealed record BrowserProfile(
    string Browser,
    string Directory,
    string DisplayName,
    string? SecurePreferencesJson,
    string? PreferencesJson);

public sealed record GuardExtensionFinding(string Browser, string Directory, string DisplayName, GuardExtensionState State)
{
    public string Label => $"{Browser} · {DisplayName}";
}

/// <summary>
/// Reads whether the blocking extension (tools/browser-extension) is installed and enabled in a Chromium profile.
/// Edge and Chrome keep every installed extension under <c>extensions.settings.&lt;id&gt;</c>; a disabled one carries
/// a non-zero <c>disable_reasons</c> (a bitmask in older builds, a list in newer ones) and a removed one disappears.
/// </summary>
public static class GuardExtensionInspector
{
    /// <summary>
    /// The state of the extension in <paramref name="profile"/>, or null when neither preferences file could be parsed
    /// (unreadable is never treated as "removed": a half-written file must not punish).
    /// </summary>
    public static GuardExtensionState? Inspect(
        BrowserProfile profile,
        Func<string, bool> isGuardPath,
        IReadOnlyCollection<string> guardIds)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(isGuardPath);
        ArgumentNullException.ThrowIfNull(guardIds);

        using JsonDocument? secure = TryParse(profile.SecurePreferencesJson);
        using JsonDocument? regular = TryParse(profile.PreferencesJson);
        if (secure is null && regular is null) return null;

        JsonElement? secureSettings = Settings(secure);
        JsonElement? regularSettings = Settings(regular);

        var matched = new HashSet<string>(StringComparer.Ordinal);
        Collect(secureSettings, isGuardPath, guardIds, matched);
        Collect(regularSettings, isGuardPath, guardIds, matched);
        if (matched.Count == 0) return GuardExtensionState.Missing;

        // Any one enabled copy (e.g. the store build next to an old unpacked one) is enough.
        foreach (string id in matched)
        {
            if (!IsDisabled(secureSettings, id) && !IsDisabled(regularSettings, id)) return GuardExtensionState.Active;
        }

        return GuardExtensionState.Disabled;
    }

    private static JsonDocument? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Settings(JsonDocument? document)
    {
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!document.RootElement.TryGetProperty("extensions", out JsonElement extensions)
            || extensions.ValueKind != JsonValueKind.Object) return null;
        if (!extensions.TryGetProperty("settings", out JsonElement settings)
            || settings.ValueKind != JsonValueKind.Object) return null;
        return settings;
    }

    private static void Collect(JsonElement? settings, Func<string, bool> isGuardPath, IReadOnlyCollection<string> guardIds, HashSet<string> matched)
    {
        if (settings is not { } all) return;
        foreach (JsonProperty extension in all.EnumerateObject())
        {
            if (extension.Value.ValueKind != JsonValueKind.Object) continue;
            if (guardIds.Contains(extension.Name, StringComparer.Ordinal))
            {
                matched.Add(extension.Name);
                continue;
            }

            if (extension.Value.TryGetProperty("path", out JsonElement path)
                && path.ValueKind == JsonValueKind.String
                && path.GetString() is { Length: > 0 } text
                && isGuardPath(text))
            {
                matched.Add(extension.Name);
            }
        }
    }

    private static bool IsDisabled(JsonElement? settings, string id)
    {
        if (settings is not { } all || !all.TryGetProperty(id, out JsonElement entry) || entry.ValueKind != JsonValueKind.Object)
            return false;

        if (entry.TryGetProperty("disable_reasons", out JsonElement reasons))
        {
            switch (reasons.ValueKind)
            {
                case JsonValueKind.Number when reasons.TryGetInt64(out long bits) && bits != 0:
                    return true;
                case JsonValueKind.Array when reasons.GetArrayLength() > 0:
                    return true;
            }
        }

        // Older builds: state 0 = disabled, 1 = enabled.
        return entry.TryGetProperty("state", out JsonElement state)
            && state.ValueKind == JsonValueKind.Number
            && state.TryGetInt32(out int value)
            && value == 0;
    }
}
