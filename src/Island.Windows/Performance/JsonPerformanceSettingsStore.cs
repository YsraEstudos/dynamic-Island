using System.Text.Json;
using Island.Windows.Storage;
using Island.Core.Performance;

namespace Island.Windows.Performance;

/// <summary>Alert settings in %LocalAppData%\DynamicIsland\performance.json, written atomically (.tmp + move).</summary>
public sealed class JsonPerformanceSettingsStore : IPerformanceSettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private Exception? _loadError;

    public JsonPerformanceSettingsStore(string? directory = null)
    {
        directory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland");
        _path = Path.Combine(directory, "performance.json");
    }

    public PerformanceAlertSettings Load()
    {
        lock (_gate)
        {
            _loadError = null;
            try
            {
                if (!File.Exists(_path)) return PerformanceAlertSettings.Default;
                PerformanceAlertSettings settings = JsonSerializer.Deserialize<PerformanceAlertSettings>(File.ReadAllText(_path), Options)
                    ?? throw new JsonException("Missing performance settings.");
                return settings.Sanitized();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return PerformanceAlertSettings.Default;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                try { AtomicJsonFile.Quarantine(_path); }
                catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException) { _loadError = recovery; }
                return PerformanceAlertSettings.Default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file may still hold recoverable settings (e.g. a transient sharing failure): keep it and
                // block writes until a later load succeeds, so the defaults cannot overwrite the data.
                _loadError = ex;
                return PerformanceAlertSettings.Default;
            }
        }
    }

    public void Save(PerformanceAlertSettings settings)
    {
        lock (_gate)
        {
            if (_loadError is not null)
                throw new IOException("Performance settings could not be read; writes are disabled until a successful reload.", _loadError);
            AtomicJsonFile.Write(_path, settings.Sanitized(), Options);
        }
    }

    /// <summary>Message of the last IO failure while loading, or null. Writes are blocked while it is set.</summary>
    public string? LoadError => _loadError?.Message;
}
