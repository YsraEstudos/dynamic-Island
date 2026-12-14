using System.Text.Json;
using Island.Core.Abstractions;
using Island.Core.Focus;
using Island.Windows.Storage;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Focus;

/// <summary>
/// JSON file with the settings captured before the punishment. Same format (and, in the app, the same file) as the
/// old Tampermonkey watchdog, so a punishment left by an older version is restored too.
/// </summary>
public sealed class JsonGuardPunishmentStore(string path, ILogger<JsonGuardPunishmentStore>? log = null) : IGuardPunishmentStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "tampermonkey-watchdog.json");

    public GuardPunishmentState? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            StoreFile? file = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path), Options);
            if (file?.PreviousColorFilter is null) return null;
            return new GuardPunishmentState(
                file.PreviousMuted,
                new ColorFilterState(
                    file.PreviousColorFilter.Active,
                    file.PreviousColorFilter.FilterType,
                    file.PreviousColorFilter.HotkeyEnabled,
                    file.PreviousColorFilter.Configuration ?? string.Empty),
                file.Source ?? string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not load the guard punishment state.");
            try { AtomicJsonFile.Quarantine(path); } catch (Exception) { /* recovery is best-effort */ }
            return null;
        }
    }

    public void Save(GuardPunishmentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var file = new StoreFile
        {
            PreviousMuted = state.PreviousMuted,
            Source = state.Source,
            PreviousColorFilter = new ColorFilterFile
            {
                Active = state.PreviousColorFilter.Active,
                FilterType = state.PreviousColorFilter.FilterType,
                HotkeyEnabled = state.PreviousColorFilter.HotkeyEnabled,
                Configuration = state.PreviousColorFilter.Configuration,
            },
        };
        try { AtomicJsonFile.Write(path, file, Options); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not save the guard punishment state.");
        }
    }

    public void Clear()
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not clear the guard punishment state.");
        }
    }

    private sealed class StoreFile
    {
        public bool PreviousMuted { get; set; }
        public string? Source { get; set; }
        public ColorFilterFile? PreviousColorFilter { get; set; }
    }

    private sealed class ColorFilterFile
    {
        public bool Active { get; set; }
        public int FilterType { get; set; }
        public int HotkeyEnabled { get; set; }
        public string? Configuration { get; set; }
    }
}
