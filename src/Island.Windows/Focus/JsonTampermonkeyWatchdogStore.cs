using System.Text.Json;
using Island.Core.Abstractions;
using Island.Core.Focus;
using Island.Windows.Storage;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Focus;

/// <summary>
/// Persists the active Tampermonkey punishment (previous mute + color-filter state) so an app restart
/// re-applies it instead of forgetting how to restore the user's original settings.
/// </summary>
public sealed class JsonTampermonkeyWatchdogStore(string path, ILogger<JsonTampermonkeyWatchdogStore>? log = null)
    : ITampermonkeyWatchdogStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public TampermonkeyWatchdogState? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            StoreFile? file = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path), Options);
            if (file?.PreviousColorFilter is null) return null;
            return new TampermonkeyWatchdogState(
                file.PreviousMuted,
                new ColorFilterState(
                    file.PreviousColorFilter.Active,
                    file.PreviousColorFilter.FilterType,
                    file.PreviousColorFilter.HotkeyEnabled,
                    file.PreviousColorFilter.Configuration ?? string.Empty),
                file.LastHeartbeatUtc,
                file.Source ?? string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not load the Tampermonkey watchdog state.");
            try { AtomicJsonFile.Quarantine(path); } catch (Exception) { /* recovery is best-effort */ }
            return null;
        }
    }

    public void Save(TampermonkeyWatchdogState state)
    {
        try
        {
            AtomicJsonFile.Write(path, new StoreFile
            {
                PreviousMuted = state.PreviousMuted,
                LastHeartbeatUtc = state.LastHeartbeatUtc,
                Source = state.Source,
                PreviousColorFilter = new ColorFilterFile
                {
                    Active = state.PreviousColorFilter.Active,
                    FilterType = state.PreviousColorFilter.FilterType,
                    HotkeyEnabled = state.PreviousColorFilter.HotkeyEnabled,
                    Configuration = state.PreviousColorFilter.Configuration,
                },
            }, Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not save the Tampermonkey watchdog state.");
        }
    }

    public void Clear()
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Could not clear the Tampermonkey watchdog state.");
        }
    }

    private sealed class StoreFile
    {
        public bool PreviousMuted { get; set; }
        public DateTimeOffset? LastHeartbeatUtc { get; set; }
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
