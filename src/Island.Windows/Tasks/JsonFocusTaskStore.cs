using System.Text;
using System.Text.Json;
using Island.Core.Tasks;
using Island.Windows.Storage;

namespace Island.Windows.Tasks;

/// <summary>
/// Stores the focus tasks in <c>%LocalAppData%\DynamicIsland\focus-tasks.json</c>, separately from the settings.
/// A malformed file is moved aside to <c>.bad</c> so the original data is never silently replaced.
/// </summary>
public sealed class JsonFocusTaskStore : IFocusTaskStore
{
    public const string FileName = "focus-tasks.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly object _gate = new();

    /// <param name="directory">Defaults to %LocalAppData%\DynamicIsland.</param>
    public JsonFocusTaskStore(string? directory = null)
    {
        string folder = directory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland");
        _path = Path.Combine(folder, FileName);
    }

    public string FilePath => _path;

    public FocusTaskData Load()
    {
        lock (_gate)
        {
            string json;
            try { json = File.ReadAllText(_path, Encoding.UTF8); }
            catch (FileNotFoundException) { return FocusTaskData.Empty; }
            catch (DirectoryNotFoundException) { return FocusTaskData.Empty; }

            try
            {
                return JsonSerializer.Deserialize<FocusTaskData>(json, ReadOptions) ?? FocusTaskData.Empty;
            }
            catch (JsonException)
            {
                // Preserve malformed user data before exposing an empty board.
                try { AtomicJsonFile.Quarantine(_path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                return FocusTaskData.Empty;
            }
        }
    }

    public void Save(FocusTaskData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate) AtomicJsonFile.Write(_path, data, WriteOptions);
    }
}
