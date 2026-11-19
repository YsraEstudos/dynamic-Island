using Island.Core.Tasks;

namespace Island.Core.Fakes;

/// <summary>Keeps focus tasks in memory: used by --demo and by tests that do not exercise the JSON file.</summary>
public sealed class InMemoryFocusTaskStore : IFocusTaskStore
{
    private readonly object _gate = new();
    private FocusTaskData _data;

    public InMemoryFocusTaskStore(FocusTaskData? seed = null) => _data = seed ?? FocusTaskData.Empty;

    /// <summary>The last snapshot handed to <see cref="Save"/>, for assertions.</summary>
    public FocusTaskData Saved
    {
        get
        {
            lock (_gate) return _data;
        }
    }

    /// <summary>When set, the next <see cref="Save"/> throws it (and leaves the snapshot unchanged), to test disk failures.</summary>
    public Exception? NextSaveFailure { get; set; }

    public FocusTaskData Load()
    {
        lock (_gate) return _data;
    }

    public void Save(FocusTaskData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            if (NextSaveFailure is { } failure)
            {
                NextSaveFailure = null;
                throw failure;
            }

            _data = data;
        }
    }
}
