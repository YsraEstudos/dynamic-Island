using System.Text;
using System.Text.Json;
using Island.Windows.Storage;
using Island.Core.Notes;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Notes;

public sealed class JsonQuickNotesStore : IQuickNotesStore
{
    private const int CurrentSchemaVersion = 1;
    private const string FileName = "notes.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly string _path;
    private readonly ILogger<JsonQuickNotesStore>? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonQuickNotesStore(string? directory = null, ILogger<JsonQuickNotesStore>? log = null)
    {
        _directory = directory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland");
        _path = Path.Combine(_directory, FileName);
        _log = log;
    }

    public async Task<IReadOnlyList<QuickNote>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return Array.Empty<QuickNote>();

            try
            {
                // Read once, letting StreamReader strip a UTF-8/UTF-16 BOM before JSON parsing, then deserialize
                // the file a single time (NotesFile carries the schema version; no second parse just to read it).
                string json;
                await using (var stream = new FileStream(
                    _path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                }

                var file = JsonSerializer.Deserialize<NotesEnvelope>(json, JsonOptions);
                if (file?.SchemaVersion is not int schemaVersion)
                    throw new JsonException("The notes schema version is missing or invalid.");
                if (schemaVersion > CurrentSchemaVersion || schemaVersion < CurrentSchemaVersion)
                    throw new UnsupportedNotesSchemaException(schemaVersion);
                if (file.Notes.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                    throw new JsonException("The notes collection is missing.");

                var notes = file.Notes.Deserialize<List<QuickNote>>(JsonOptions)
                    ?? throw new JsonException("The notes collection is missing.");
                ValidateNotes(notes);
                return Array.AsReadOnly(notes.ToArray());
            }
            catch (UnsupportedNotesSchemaException)
            {
                throw;
            }
            catch (JsonException exception)
            {
                var recoveryPath = Quarantine();
                _log?.LogWarning(exception, "Invalid quick notes JSON was moved to {RecoveryPath}.", recoveryPath);
                return Array.Empty<QuickNote>();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IReadOnlyList<QuickNote> notes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notes);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var snapshot = new NotesFile
            {
                SchemaVersion = CurrentSchemaVersion,
                Notes = notes.ToList()
            };

            await AtomicJsonFile.WriteAsync(_path, snapshot, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string Quarantine()
    {
        try { return AtomicJsonFile.Quarantine(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Could not move the invalid file aside; still return the empty collection instead of throwing.
            return _path;
        }
    }

    private static void ValidateNotes(IEnumerable<QuickNote?> notes)
    {
        foreach (var note in notes)
        {
            if (note is null
                || note.Title is null
                || note.Content is null
                || note.Checklist is null
                || note.Tags is null
                || !Enum.IsDefined(note.Color))
            {
                throw new JsonException("A quick note contains invalid or missing fields.");
            }

            if (note.Checklist.Any(item => item is null || item.Text is null)
                || note.Tags.Any(tag => tag is null))
            {
                throw new JsonException("A quick note contains an invalid checklist item or tag.");
            }
        }
    }



    /// <summary>Read shape: the schema version is checked before the notes payload is materialized, so an
    /// unsupported schema with a different notes layout is rejected untouched instead of being quarantined.</summary>
    private sealed class NotesEnvelope
    {
        public int? SchemaVersion { get; set; }
        public JsonElement Notes { get; set; }
    }

    private sealed class NotesFile
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public List<QuickNote> Notes { get; set; } = [];
    }
}

public sealed class UnsupportedNotesSchemaException : Exception
{
    public UnsupportedNotesSchemaException(int schemaVersion)
        : base($"Quick notes schema version {schemaVersion} is not supported.")
    {
        SchemaVersion = schemaVersion;
    }

    public int SchemaVersion { get; }
}
