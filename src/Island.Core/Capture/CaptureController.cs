using System.Diagnostics;
using Island.Core.Application;
using Island.Core.Abstractions;
using Island.Core.Models;

namespace Island.Core.Capture;

/// <summary>
/// Print and recording use cases for the Capture widget. Saves files into one folder, keeps the recording state and
/// reports results as island notices. Backend calls run through <see cref="IScreenCaptureService"/>, so this class has
/// no Windows code and is covered by unit tests. Safe to call from the UI thread; <see cref="Changed"/> may be raised
/// from any thread (the widget marshals it).
/// </summary>
public sealed class CaptureController : IDisposable
{
    /// <summary>Notice glyph keys understood by the island's notice view.</summary>
    public const string PrintGlyph = "capture-print";
    public const string RecordGlyph = "capture-record";
    private static readonly TimeSpan RecordingOperationTimeout = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _recordingOperations = new(1, 1);
    private readonly IScreenCaptureService _capture;
    private readonly Action<Notice> _notify;
    private readonly TimeProvider _clock;
    private readonly Func<string, bool> _fileExists;
    private readonly RecordingStateMachine _state = new();
    private string? _lastScreenshot;
    private string? _recordingPath;
    private DateTimeOffset _recordingStarted;
    private Task<bool>? _startOperation;
    private Task<bool>? _stopOperation;
    private bool _disposed;
    private bool _handoffRequested;
    private bool _stopFailurePending;

    /// <param name="capture">Backend that takes screenshots and records video.</param>
    /// <param name="folder">Folder that receives every capture (created by the backend on first write).</param>
    /// <param name="notify">Shows a temporary island notice.</param>
    /// <param name="latestScreenshotPath">The newest existing screenshot, so the widget can show it after a restart.</param>
    /// <param name="clock">Time source; defaults to the system clock.</param>
    /// <param name="fileExists">Name check used to avoid overwriting; defaults to File.Exists.</param>
    public CaptureController(
        IScreenCaptureService capture,
        string folder,
        Action<Notice> notify,
        string? latestScreenshotPath = null,
        TimeProvider? clock = null,
        Func<string, bool>? fileExists = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        Folder = !string.IsNullOrWhiteSpace(folder) ? folder : throw new ArgumentException("A folder is required.", nameof(folder));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _lastScreenshot = latestScreenshotPath;
        _clock = clock ?? TimeProvider.System;
        _fileExists = fileExists ?? File.Exists;
        _capture.RecordingEnded += OnBackendRecordingEnded;
    }

    /// <summary>Raised after any state change (phase, last screenshot). May be raised from any thread.</summary>
    public event Action? Changed;

    public string Folder { get; }

    public RecordingPhase Phase
    {
        get
        {
            lock (_gate) return _state.Phase;
        }
    }

    /// <summary>Time since the recording started, or zero when none is running.</summary>
    public TimeSpan RecordingElapsed
    {
        get
        {
            lock (_gate)
            {
                if (!_state.IsRecording) return TimeSpan.Zero;
                return _clock.GetUtcNow() - _recordingStarted;
            }
        }
    }

    /// <summary>Full path of the newest screenshot taken in this folder, or null when there is none.</summary>
    public string? LastScreenshotPath
    {
        get
        {
            lock (_gate) return _lastScreenshot;
        }
    }

    /// <summary>Takes one screenshot. Allowed while recording. Returns true when the file was saved.</summary>
    public async Task<bool> TakeScreenshotAsync()
    {
        string path;
        lock (_gate)
        {
            if (_disposed) return false;
            path = NewPath(CaptureNaming.ScreenshotFileName(_clock.GetLocalNow().DateTime));
        }

        bool saved = await SafeAsync(() => _capture.SaveScreenshotAsync(path));
        if (!saved)
        {
            _notify(new Notice("Print não salvo", "Veja os logs", PrintGlyph));
            return false;
        }

        lock (_gate) _lastScreenshot = path;
        RaiseChanged();
        _notify(new Notice("Print salvo", "Pasta Capturas", PrintGlyph));
        return true;
    }

    /// <summary>Starts a recording when idle, or stops the current one. Returns true when the call changed the recording.</summary>
    public Task<bool> ToggleRecordingAsync()
    {
        bool recording;
        lock (_gate) recording = _state.IsRecording;
        return recording ? StopRecordingAsync() : StartRecordingAsync();
    }

    public async Task<bool> StartRecordingAsync()
    {
        if (!await _recordingOperations.WaitAsync(RecordingOperationTimeout).ConfigureAwait(false)) return false;
        TaskCompletionSource<bool> completion;
        string path;
        try
        {
            lock (_gate)
            {
                if (_disposed || _handoffRequested || !_state.BeginStart()) return false;
                path = NewPath(CaptureNaming.RecordingFileName(_clock.GetLocalNow().DateTime));
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _startOperation = completion.Task;
            }
            RaiseChanged();
            _ = CompleteStartAsync(path, completion);
        }
        finally { _recordingOperations.Release(); }

        return await completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the active recording, joining a stop already in progress or waiting for an in-flight start to finish
    /// first (the lock-screen/suspend path can arrive while the backend is still creating the encoder).
    /// </summary>
    public async Task<bool> StopRecordingAsync()
    {
        long startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan remaining = RecordingOperationTimeout - Stopwatch.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero
                || !await _recordingOperations.WaitAsync(remaining).ConfigureAwait(false)) return false;

            Task<bool>? pendingStart = null;
            Task<bool>? pendingStop = null;
            TaskCompletionSource<bool>? startStop = null;
            TimeSpan stopLength = TimeSpan.Zero;
            try
            {
                lock (_gate)
                {
                    if (_disposed) return false;
                    pendingStop = _stopOperation;
                    pendingStart = pendingStop is null ? _startOperation : null;
                    if (pendingStart is null && pendingStop is null)
                    {
                        if (!_state.BeginStop()) return false;
                        stopLength = _clock.GetUtcNow() - _recordingStarted;
                        startStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        pendingStop = _stopOperation = startStop.Task;
                    }
                }

                if (startStop is not null)
                {
                    RaiseChanged();
                    _ = CompleteStopAsync(startStop, stopLength);
                }
            }
            finally { _recordingOperations.Release(); }

            remaining = RecordingOperationTimeout - Stopwatch.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero)
            {
                _notify(new Notice("Gravação finalizando", "Aguarde a conclusão antes de fechar", RecordGlyph));
                return false;
            }
            try
            {
                if (pendingStart is not null)
                {
                    // Start failed: the next pass sees Idle and returns false; start succeeded: the next pass stops it.
                    _ = await pendingStart.WaitAsync(remaining).ConfigureAwait(false);
                    continue;
                }
                if (pendingStop is not null) return await pendingStop.WaitAsync(remaining).ConfigureAwait(false);
                return false;
            }
            catch (TimeoutException)
            {
                _notify(new Notice("Gravação finalizando", "Aguarde a conclusão antes de fechar", RecordGlyph));
                return false;
            }
        }
    }

    /// <summary>
    /// Prevents new recordings, waits for any in-flight start or stop, and finalizes the current file before a process
    /// handoff such as an update. Call <see cref="CancelHandoffPreparation"/> if the handoff is abandoned.
    /// </summary>
    public async Task<bool> StopRecordingForHandoffAsync()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _handoffRequested = true;
        }

        long startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan remaining = RecordingOperationTimeout - Stopwatch.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero
                || !await _recordingOperations.WaitAsync(remaining).ConfigureAwait(false)) return false;

            Task<bool>? pendingStart = null;
            Task<bool>? pendingStop = null;
            TaskCompletionSource<bool>? startStop = null;
            TimeSpan stopLength = TimeSpan.Zero;
            try
            {
                lock (_gate)
                {
                    if (_disposed) return false;
                    pendingStart = _startOperation;
                    pendingStop = _stopOperation;
                    if (pendingStart is null && pendingStop is null)
                    {
                        if (_state.Phase == RecordingPhase.Idle)
                        {
                            bool result = !_stopFailurePending;
                            _stopFailurePending = false;
                            return result;
                        }

                        if (!_state.BeginStop()) return false;
                        stopLength = _clock.GetUtcNow() - _recordingStarted;
                        startStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        pendingStop = _stopOperation = startStop.Task;
                    }
                }

                if (startStop is not null)
                {
                    RaiseChanged();
                    _ = CompleteStopAsync(startStop, stopLength);
                }
            }
            finally { _recordingOperations.Release(); }

            remaining = RecordingOperationTimeout - Stopwatch.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero) return false;
            try
            {
                if (pendingStart is not null)
                {
                    _ = await pendingStart.WaitAsync(remaining).ConfigureAwait(false);
                    continue;
                }

                if (pendingStop is not null) return await pendingStop.WaitAsync(remaining).ConfigureAwait(false);
            }
            catch (TimeoutException) { return false; }
        }
    }

    /// <summary>Allows new recordings again when an update or other process handoff is cancelled.</summary>
    public void CancelHandoffPreparation()
    {
        lock (_gate)
        {
            if (!_disposed) _handoffRequested = false;
        }
    }

    /// <summary>Stops a running recording before the app exits. Waits a few seconds so the file is finalized.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _handoffRequested = true;
        }

        _capture.RecordingEnded -= OnBackendRecordingEnded;
        try { DrainRecordingForDisposeAsync().WaitAsync(RecordingOperationTimeout).GetAwaiter().GetResult(); }
        catch (Exception) { /* The backend logs its own failures; shutdown must continue. */ }
    }

    private async Task CompleteStartAsync(string path, TaskCompletionSource<bool> completion)
    {
        bool started = await SafeAsync(() => _capture.StartRecordingAsync(path)).ConfigureAwait(false);
        lock (_gate)
        {
            started = started && _capture.IsRecording;
            if (started)
            {
                _state.StartSucceeded();
                _recordingPath = path;
                _recordingStarted = _clock.GetUtcNow();
                _stopFailurePending = false;
            }
            else
            {
                _state.StartFailed();
            }
            if (ReferenceEquals(_startOperation, completion.Task)) _startOperation = null;
        }
        completion.TrySetResult(started);
        RaiseChanged();
        _notify(started
            ? new Notice("Gravação iniciada", "Pare com Ctrl+Alt+R", RecordGlyph)
            : new Notice("Gravação não iniciou", "Veja os logs", RecordGlyph));
    }

    private async Task CompleteStopAsync(TaskCompletionSource<bool> completion, TimeSpan length)
    {
        bool stopped = await SafeAsync(() => _capture.StopRecordingAsync()).ConfigureAwait(false);
        lock (_gate)
        {
            _state.StopCompleted();
            _recordingPath = null;
            _stopFailurePending = !stopped;
            if (ReferenceEquals(_stopOperation, completion.Task)) _stopOperation = null;
        }
        completion.TrySetResult(stopped);
        RaiseChanged();
        _notify(stopped
            ? new Notice("Gravação salva", $"{ElapsedTime.Format(length)} em Capturas", RecordGlyph)
            : new Notice("Gravação não finalizada", "Veja os logs", RecordGlyph));
    }

    private async Task DrainRecordingForDisposeAsync()
    {
        while (true)
        {
            if (!await _recordingOperations.WaitAsync(RecordingOperationTimeout).ConfigureAwait(false))
                throw new TimeoutException("The capture controller could not enter its shutdown state.");

            Task<bool>? pending;
            TaskCompletionSource<bool>? startStop = null;
            TimeSpan stopLength = TimeSpan.Zero;
            try
            {
                lock (_gate)
                {
                    pending = _startOperation ?? _stopOperation;
                    if (pending is null && _state.IsRecording)
                    {
                        _state.BeginStop();
                        stopLength = _clock.GetUtcNow() - _recordingStarted;
                        startStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        pending = _stopOperation = startStop.Task;
                    }
                }

                if (startStop is not null)
                {
                    RaiseChanged();
                    _ = CompleteStopAsync(startStop, stopLength);
                }
            }
            finally { _recordingOperations.Release(); }

            if (pending is null) return;
            _ = await pending.ConfigureAwait(false);
        }
    }

    private void OnBackendRecordingEnded(object? sender, EventArgs e)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state.EndedByBackend();
            _recordingPath = null;
        }
        if (!changed) return;

        RaiseChanged();
        _notify(new Notice("Gravação interrompida", "Veja os logs", RecordGlyph));
    }

    /// <summary>Builds a path in the folder for a file name that does not exist yet. Call under the lock.</summary>
    private string NewPath(string fileName)
    {
        string unique = CaptureNaming.MakeUnique(fileName, candidate => _fileExists(Path.Combine(Folder, candidate)));
        return Path.Combine(Folder, unique);
    }

    /// <summary>Backend calls report failure by value; an unexpected exception is treated as a failure too.</summary>
    private static async Task<bool> SafeAsync(Func<Task<bool>> call)
    {
        try { return await call().ConfigureAwait(false); }
        catch (Exception) { return false; }
    }

    private static async Task<bool> SafeAsync(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; /* The backend logs its own failures. */ }
    }

    private void RaiseChanged() => SafeEvents.Raise(Changed, ex => System.Diagnostics.Trace.TraceWarning("Changed listener failed: {0}", ex));
}
