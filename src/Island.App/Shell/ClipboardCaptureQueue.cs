using Island.Core.Clipboard;

namespace Island.App.Shell;

/// <summary>
/// Serializes clipboard-history processing while bounding image input bytes held by queued and in-flight work.
/// When a burst exceeds the budget, the oldest pending images are dropped; text entries stay in FIFO order.
/// </summary>
internal sealed class ClipboardCaptureQueue : IAsyncDisposable
{
    internal const long ImageByteBudget = 64L * 1024 * 1024;

    private readonly Func<ClipboardItem, Task> _process;
    private readonly Action<Exception>? _onError;
    private readonly object _gate = new();
    private readonly LinkedList<ClipboardItem> _pending = new();
    private readonly SemaphoreSlim _available = new(0, 1);
    private readonly Task _worker;
    private long _pendingImageBytes;
    private long _inFlightImageBytes;
    private long _droppedImageCount;
    private bool _stopping;
    private bool _disposed;

    internal ClipboardCaptureQueue(Func<ClipboardItem, Task> process, Action<Exception>? onError = null)
    {
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _onError = onError;
        _worker = Task.Run(ProcessAsync);
    }

    internal long PendingImageBytes { get { lock (_gate) return _pendingImageBytes; } }
    internal long InFlightImageBytes { get { lock (_gate) return _inFlightImageBytes; } }
    internal long PipelineImageBytes { get { lock (_gate) return _pendingImageBytes + _inFlightImageBytes; } }
    internal int PendingItemCount { get { lock (_gate) return _pending.Count; } }
    internal long DroppedImageCount { get { lock (_gate) return _droppedImageCount; } }

    /// <summary>Queues a capture. Returns false if the queue is stopping or the image cannot fit the budget.</summary>
    internal bool Enqueue(ClipboardItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            if (_stopping) return false;

            long imageBytes = GetImageBytes(item);
            if (imageBytes > ImageByteBudget)
            {
                _droppedImageCount++;
                return false;
            }

            while (imageBytes > 0 && _pendingImageBytes + _inFlightImageBytes > ImageByteBudget - imageBytes)
            {
                LinkedListNode<ClipboardItem>? oldestImage = _pending.First;
                while (oldestImage is not null && GetImageBytes(oldestImage.Value) == 0)
                    oldestImage = oldestImage.Next;

                if (oldestImage is null)
                {
                    _droppedImageCount++;
                    return false;
                }

                _pendingImageBytes -= GetImageBytes(oldestImage.Value);
                _pending.Remove(oldestImage);
                _droppedImageCount++;
            }

            _pending.AddLast(item);
            _pendingImageBytes += imageBytes;
            SignalWorker();
            return true;
        }
    }

    /// <summary>Stops accepting captures and completes every item still queued.</summary>
    internal Task CompleteAsync()
    {
        lock (_gate)
        {
            if (_disposed) return _worker;
            _stopping = true;
            SignalWorker();
            return _worker;
        }
    }

    /// <summary>Discards the in-memory backlog and lets the current operation finish off the UI thread.</summary>
    internal void DiscardPending()
    {
        lock (_gate)
        {
            _stopping = true;
            _pending.Clear();
            _pendingImageBytes = 0;
            SignalWorker();
        }
    }

    private async Task ProcessAsync()
    {
        while (true)
        {
            ClipboardItem? item;
            long imageBytes;
            lock (_gate)
            {
                if (_pending.First is { } first)
                {
                    item = first.Value;
                    _pending.RemoveFirst();
                    imageBytes = GetImageBytes(item);
                    _pendingImageBytes -= imageBytes;
                    _inFlightImageBytes = imageBytes;
                }
                else if (_stopping)
                {
                    return;
                }
                else
                {
                    item = null;
                    imageBytes = 0;
                }
            }

            if (item is null)
            {
                await _available.WaitAsync().ConfigureAwait(false);
                continue;
            }

            try
            {
                await _process(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try { _onError?.Invoke(ex); }
                catch { /* Reporting must not stop the queue from draining. */ }
            }
            finally
            {
                if (imageBytes > 0)
                {
                    lock (_gate) _inFlightImageBytes = 0;
                }
            }
        }
    }

    private void SignalWorker()
    {
        if (!_disposed && _available.CurrentCount == 0) _available.Release();
    }

    private static long GetImageBytes(ClipboardItem item) =>
        item.Kind == ClipboardKind.Image ? item.ImageBytes?.LongLength ?? 0 : 0;

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _available.Dispose();
        }
    }
}
