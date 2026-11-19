using System.Security;

namespace Island.Core.Tasks;

/// <summary>
/// Owns the live list of focus tasks and the task bound to the current pomodoro. Every change is written to the store
/// before it is published, so a failed load never overwrites user data. A save that fails on disk keeps the change in
/// memory (reported through <see cref="SaveError"/>) instead of dropping what the user just did, because the board is
/// also written from the Pomodoro timer thread when a focus ends.
/// Thread-safe; <see cref="Changed"/> is raised outside the lock and on an arbitrary thread.
/// </summary>
public sealed class FocusTaskBoard
{
    public const int MaxTitleLength = 120;
    public const int MinPlannedPomodoros = 1;
    public const int MaxPlannedPomodoros = 24;

    private readonly object _gate = new();
    private readonly IFocusTaskStore _store;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Exception? _loadError;
    private FocusTaskData _data;
    private Exception? _saveError;

    public FocusTaskBoard(IFocusTaskStore store, Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? (() => DateTimeOffset.Now);
        try
        {
            _data = Normalize(store.Load());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            _data = FocusTaskData.Empty;
            _loadError = exception;
        }
    }

    /// <summary>Raised after every change to the tasks or to the bound task.</summary>
    public event Action? Changed;

    /// <summary>Whether the stored tasks were read successfully; false disables every write.</summary>
    public bool IsAvailable => _loadError is null;

    /// <summary>The storage error that prevented loading, if any.</summary>
    public Exception? LoadError => _loadError;

    /// <summary>The last write that failed on disk while the change was still applied in memory.</summary>
    public Exception? SaveError
    {
        get
        {
            lock (_gate) return _saveError;
        }
    }

    public Guid? ActiveTaskId
    {
        get
        {
            lock (_gate) return _data.ActiveTaskId;
        }
    }

    /// <summary>The task bound to the current or next pomodoro, or null.</summary>
    public FocusTask? Active
    {
        get
        {
            lock (_gate) return _data.Tasks.FirstOrDefault(task => task.Id == _data.ActiveTaskId && !task.IsCompleted);
        }
    }

    /// <summary>Pending tasks: the bound one first, then the oldest.</summary>
    public IReadOnlyList<FocusTask> Pending
    {
        get
        {
            lock (_gate)
            {
                return _data.Tasks
                    .Where(task => !task.IsCompleted)
                    .OrderByDescending(task => task.Id == _data.ActiveTaskId)
                    .ThenBy(task => task.CreatedAt)
                    .ThenBy(task => task.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
            }
        }
    }

    /// <summary>Completed tasks, most recently completed first.</summary>
    public IReadOnlyList<FocusTask> Completed
    {
        get
        {
            lock (_gate)
            {
                return _data.Tasks
                    .Where(task => task.IsCompleted)
                    .OrderByDescending(task => task.CompletedAt)
                    .ThenBy(task => task.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
            }
        }
    }

    public FocusTask? Find(Guid id)
    {
        lock (_gate) return _data.Tasks.FirstOrDefault(task => task.Id == id);
    }

    /// <summary>
    /// Adds a pending task. <paramref name="plannedPomodoros"/> is clamped to 1..24 and the title is trimmed to
    /// <see cref="MaxTitleLength"/> characters. Throws <see cref="ArgumentException"/> for a blank title.
    /// </summary>
    public FocusTask Add(string title, int plannedPomodoros = 1)
    {
        string normalized = NormalizeTitle(title);
        var created = new FocusTask(Guid.NewGuid(), normalized, _clock(),
            Math.Clamp(plannedPomodoros, MinPlannedPomodoros, MaxPlannedPomodoros));
        Commit(data => data with { Tasks = data.Tasks.Append(created).ToArray() });
        return created;
    }

    public bool Rename(Guid id, string title)
    {
        string normalized = NormalizeTitle(title);
        return Update(id, task => task.Title == normalized ? null : task with { Title = normalized });
    }

    /// <summary>Changes how many pomodoros the task is expected to take (clamped to 1..24).</summary>
    public bool SetPlannedPomodoros(Guid id, int planned)
    {
        int clamped = Math.Clamp(planned, MinPlannedPomodoros, MaxPlannedPomodoros);
        return Update(id, task => task.PlannedPomodoros == clamped ? null : task with { PlannedPomodoros = clamped });
    }

    /// <summary>Binds a pending task to the current (or next) pomodoro. Replaces any previous binding.</summary>
    public bool Assign(Guid id)
    {
        lock (_gate)
        {
            EnsureWritable();
            FocusTask? task = _data.Tasks.FirstOrDefault(item => item.Id == id && !item.IsCompleted);
            if (task is null || _data.ActiveTaskId == id) return false;
            _data = _data with { ActiveTaskId = id };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Unbinds the task of the current pomodoro; the task itself stays pending.</summary>
    public bool ClearActive()
    {
        lock (_gate)
        {
            if (_data.ActiveTaskId is null) return false;
            EnsureWritable();
            _data = _data with { ActiveTaskId = null };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Marks a task as completed and unbinds it when it was the task of the current pomodoro.</summary>
    public bool Complete(Guid id)
    {
        lock (_gate)
        {
            EnsureWritable();
            FocusTask? task = _data.Tasks.FirstOrDefault(item => item.Id == id);
            if (task is null || task.IsCompleted) return false;
            DateTimeOffset now = _clock();
            _data = _data with
            {
                Tasks = _data.Tasks.Select(item => item.Id == id ? item with { CompletedAt = now } : item).ToArray(),
                ActiveTaskId = _data.ActiveTaskId == id ? null : _data.ActiveTaskId,
            };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Returns a completed task to the pending list.</summary>
    public bool Reopen(Guid id)
    {
        lock (_gate)
        {
            EnsureWritable();
            FocusTask? task = _data.Tasks.FirstOrDefault(item => item.Id == id);
            if (task is null || !task.IsCompleted) return false;
            _data = _data with
            {
                Tasks = _data.Tasks.Select(item => item.Id == id ? item with { CompletedAt = null } : item).ToArray(),
            };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    public bool Delete(Guid id)
    {
        lock (_gate)
        {
            EnsureWritable();
            if (!_data.Tasks.Any(task => task.Id == id)) return false;
            _data = _data with
            {
                Tasks = _data.Tasks.Where(task => task.Id != id).ToArray(),
                ActiveTaskId = _data.ActiveTaskId == id ? null : _data.ActiveTaskId,
            };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Counts one finished focus phase for the task. Called when a focus ends, whether or not the user then marks the
    /// task as completed. Completed tasks are not counted again.
    /// </summary>
    public bool RecordPomodoro(Guid id)
    {
        lock (_gate)
        {
            EnsureWritable();
            FocusTask? task = _data.Tasks.FirstOrDefault(item => item.Id == id);
            if (task is null || task.IsCompleted) return false;
            _data = _data with
            {
                Tasks = _data.Tasks.Select(item => item.Id == id ? item with { PomodorosSpent = item.PomodorosSpent + 1 } : item).ToArray(),
            };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Replaces one task from a projection; returns false when nothing changed. Used by the small mutations above.</summary>
    private bool Update(Guid id, Func<FocusTask, FocusTask?> project)
    {
        lock (_gate)
        {
            EnsureWritable();
            FocusTask? task = _data.Tasks.FirstOrDefault(item => item.Id == id);
            if (task is null) return false;
            FocusTask? replacement = project(task);
            if (replacement is null) return false;
            _data = _data with
            {
                Tasks = _data.Tasks.Select(item => item.Id == id ? replacement : item).ToArray(),
            };
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    private void Commit(Func<FocusTaskData, FocusTaskData> createNext)
    {
        lock (_gate)
        {
            EnsureWritable();
            _data = createNext(_data);
            SaveLocked();
        }

        Changed?.Invoke();
    }

    /// <summary>Writes the current snapshot. A disk failure is reported but never discards the in-memory change. Caller holds the lock.</summary>
    private void SaveLocked()
    {
        try
        {
            _store.Save(_data);
            _saveError = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            _saveError = exception;
        }
    }

    private void EnsureWritable()
    {
        if (_loadError is not null)
            throw new IOException("Focus tasks could not be loaded; writes are disabled to protect existing data.", _loadError);
    }

    private static FocusTaskData Normalize(FocusTaskData? data)
    {
        var ids = new HashSet<Guid>();
        var tasks = new List<FocusTask>();
        foreach (FocusTask? task in data?.Tasks ?? Array.Empty<FocusTask>())
        {
            if (task is null || string.IsNullOrWhiteSpace(task.Title)) continue;
            Guid id = task.Id;
            if (id == Guid.Empty || !ids.Add(id))
            {
                Guid replacement;
                do { replacement = Guid.NewGuid(); } while (!ids.Add(replacement));
                id = replacement;
            }

            tasks.Add(task with
            {
                Id = id,
                Title = task.Title.Trim(),
                PlannedPomodoros = Math.Clamp(task.PlannedPomodoros, MinPlannedPomodoros, MaxPlannedPomodoros),
                PomodorosSpent = Math.Max(0, task.PomodorosSpent),
            });
        }

        Guid? active = data?.ActiveTaskId;
        if (active is not null && !tasks.Any(task => task.Id == active && !task.IsCompleted)) active = null;
        return new FocusTaskData { Tasks = tasks.ToArray(), ActiveTaskId = active };
    }

    private static string NormalizeTitle(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        string trimmed = title.Trim();
        return trimmed.Length <= MaxTitleLength ? trimmed : trimmed[..MaxTitleLength].TrimEnd();
    }
}
