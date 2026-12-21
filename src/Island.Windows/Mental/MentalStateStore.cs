using System.Text.Json;
using Island.Core.Mental;
using Island.Windows.Storage;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Mental;

/// <summary>Atomic JSON store for <see cref="MentalStateSnapshot"/> at %LocalAppData%\DynamicIsland\mental-state.json.</summary>
public sealed class MentalStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<MentalStateStore>? _log;
    private readonly object _writeLock = new();

    public MentalStateStore(string? path = null, ILogger<MentalStateStore>? log = null)
    {
        _path = path ?? DefaultPath;
        _log = log;
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "mental-state.json");

    public MentalStateSnapshot? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            string json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<MentalStateSnapshot>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.LogWarning(ex, "Could not load mental state from {Path}; starting fresh.", _path);
            return null;
        }
    }

    public void Save(MentalStateSnapshot snapshot)
    {
        lock (_writeLock)
        {
            try
            {
                AtomicJsonFile.Write(_path, snapshot, JsonOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _log?.LogWarning(ex, "Could not save mental state to {Path}.", _path);
            }
        }
    }
}
