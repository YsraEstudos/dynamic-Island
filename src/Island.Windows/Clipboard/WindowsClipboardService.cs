using System.Runtime.InteropServices;
using System.Text;
using Island.Core.Clipboard;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Clipboard;

/// <summary>
/// Watches the system clipboard and captures user copies of text and images. Event-driven: a message-only window
/// on a dedicated thread receives WM_CLIPBOARDUPDATE. There is no polling.
/// <para>
/// Captured items are raised from the message thread; subscribers marshal to their own thread.
/// Content that password managers mark as private, and anything this process writes itself, is never raised.
/// </para>
/// </summary>
public sealed class WindowsClipboardService : IClipboardService
{
    private const int MaxTextChars = 20_000;
    private const int DebounceMs = 300;
    private const int OpenAttempts = 5;
    private const int OpenRetryDelayMs = 20;
    private const int WriteAttempts = 3;
    private const int ReadAttempts = 3;
    private const int ErrorClipboardNotOpen = 1418;

    private readonly ILogger<WindowsClipboardService>? _logger;
    private readonly Func<uint, ClipboardItem?> _capture;
    private readonly Func<bool> _captureEnabled;

    // Registered formats used for the privacy checks and PNG input/output. 0 means registration failed.
    private readonly uint _formatExcludeFromMonitoring;
    private readonly uint _formatCanIncludeInHistory;
    private readonly uint _formatCanUploadToCloud;
    private readonly uint _formatPng;

    private readonly object _lifecycle = new();
    private readonly object _state = new();   // guards _ownSequence, _lastText, _lastTextTick
    private readonly object _clipboardIoGate = new();   // serializes clipboard reads and writes in this process

    private volatile MessageWindowThread? _window;
    private volatile bool _disposed;
    private bool _started;

    // Our own writes: suppress while in progress, then ignore the update whose sequence number matches the write.
    private int _suppressDepth;
    private uint? _ownSequence;

    private string? _lastText;
    private long _lastTextTick;

    public WindowsClipboardService(ILogger<WindowsClipboardService>? logger = null,
        Func<uint, ClipboardItem?>? capture = null, Func<bool>? captureEnabled = null)
    {
        _logger = logger;
        _capture = capture ?? (sequence =>
        {
            lock (_clipboardIoGate) return ReadSnapshot(sequence, Environment.ProcessId);
        });
        _captureEnabled = captureEnabled ?? (() => true);
        _formatExcludeFromMonitoring = RegisterFormat("ExcludeClipboardContentFromMonitorProcessing");
        _formatCanIncludeInHistory = RegisterFormat("CanIncludeInClipboardHistory");
        _formatCanUploadToCloud = RegisterFormat("CanUploadToCloudClipboard");
        _formatPng = RegisterFormat("PNG");
    }

    public event EventHandler<ClipboardItem>? ItemCaptured;

    /// <summary>Creates the listener window and starts watching the clipboard. Idempotent.</summary>
    public void Start()
    {
        lock (_lifecycle)
        {
            if (_started || _disposed) return;

            var window = new MessageWindowThread("Clipboard", OnWindowMessage, _logger);
            if (!window.Start())
            {
                _logger?.LogWarning("Clipboard listener window could not be created; clipboard capture is disabled.");
                window.Dispose();
                return;
            }

            IntPtr hwnd = window.Handle;
            if (!window.Invoke(() => NativeMethods.AddClipboardFormatListener(hwnd)))
            {
                _logger?.LogWarning("AddClipboardFormatListener failed; clipboard capture is disabled.");
                window.Dispose();
                return;
            }

            _window = window;
            _started = true;
        }
    }

    /// <summary>Puts text on the clipboard. Never raises ItemCaptured for this write.</summary>
    public void SetText(string text)
    {
        try
        {
            if (string.IsNullOrEmpty(text)) return;
            byte[] utf16 = Encoding.Unicode.GetBytes(text + '\0');   // CF_UNICODETEXT is null-terminated
            if (!WriteClipboard((NativeMethods.CF_UNICODETEXT, utf16)))
                _logger?.LogWarning("SetText: the clipboard could not be written.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SetText failed.");
        }
    }

    /// <summary>
    /// Puts an image on the clipboard. BMP goes out as CF_DIB (file header stripped); PNG goes out under the "PNG"
    /// format. Other formats are rejected because nothing here decodes them.
    /// </summary>
    public void SetImage(byte[] imageBytes)
    {
        try
        {
            if (imageBytes is null || imageBytes.Length == 0 || imageBytes.Length > ClipboardImageConverter.MaxImageBytes) return;

            if (ClipboardImageConverter.IsBmp(imageBytes))
            {
                if (!WriteClipboard((NativeMethods.CF_DIB, ClipboardImageConverter.BmpToDib(imageBytes))))
                    _logger?.LogWarning("SetImage: the clipboard could not be written.");
            }
            else if (ClipboardImageConverter.IsPng(imageBytes))
            {
                if (_formatPng == 0)
                {
                    _logger?.LogWarning("SetImage: the 'PNG' clipboard format could not be registered.");
                    return;
                }
                if (!WriteClipboard((_formatPng, imageBytes)))
                    _logger?.LogWarning("SetImage: the clipboard could not be written.");
            }
            else
            {
                _logger?.LogWarning("SetImage: only BMP and PNG bytes are supported.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SetImage failed.");
        }
    }

    public void Dispose()
    {
        MessageWindowThread? window;
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            window = _window;
            _window = null;
        }
        if (window is null) return;

        IntPtr hwnd = window.Handle;
        window.Invoke(() => NativeMethods.RemoveClipboardFormatListener(hwnd));
        window.Dispose();
    }

    private static uint RegisterFormat(string name)
    {
        try { return NativeMethods.RegisterClipboardFormatW(name); }
        catch (Exception) { return 0; }
    }

    private IntPtr? OnWindowMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != NativeMethods.WM_CLIPBOARDUPDATE) return null;
        HandleClipboardUpdate();
        return IntPtr.Zero;
    }

    private void HandleClipboardUpdate()
    {
        if (_disposed || !_captureEnabled() || Volatile.Read(ref _suppressDepth) > 0) return;

        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        lock (_state)
        {
            if (_ownSequence == sequence) return;
        }

        ClipboardItem? item = _capture(sequence);
        if (item is null || Volatile.Read(ref _suppressDepth) > 0 ||
            NativeMethods.GetClipboardSequenceNumber() != sequence) return;

        if (item.Text is { } text)
        {
            long now = Environment.TickCount64;
            lock (_state)
            {
                if (text == _lastText && now - _lastTextTick < DebounceMs) return;
                _lastText = text;
                _lastTextTick = now;
            }
        }

        if (!_disposed) RaiseItemCaptured(item);
    }

    /// <summary>Copies a single clipboard sequence while holding the native clipboard lock.</summary>
    public ClipboardItem? ReadSnapshot(uint sequence, int ownerProcessId)
    {
        for (int attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            if (NativeMethods.GetClipboardSequenceNumber() != sequence) return null;
            if (!TryOpenClipboard(IntPtr.Zero))
            {
                _logger?.LogDebug("Clipboard is busy; skipping this update.");
                return null;
            }

            try
            {
                if (NativeMethods.GetClipboardSequenceNumber() != sequence) return null;
                var item = ReadCapturableItem(ownerProcessId);
                return NativeMethods.GetClipboardSequenceNumber() == sequence ? item : null;
            }
            catch (ClipboardLockLostException)
            {
                _logger?.LogDebug("The clipboard lock was lost while reading (attempt {Attempt}).", attempt);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Reading the clipboard failed.");
                return null;
            }
            finally
            {
                NativeMethods.CloseClipboard();
            }

            if (attempt < ReadAttempts) Thread.Sleep(OpenRetryDelayMs);
        }

        return null;
    }

    private ClipboardItem? ReadCapturableItem(int ownerProcessId)
    {
        IntPtr owner = NativeMethods.GetClipboardOwner();
        if (owner != IntPtr.Zero)
        {
            NativeMethods.GetWindowThreadProcessId(owner, out uint pid);
            if (pid == (uint)ownerProcessId) return null;
        }

        if (IsMarkedPrivate()) return null;

        if (NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_UNICODETEXT))
        {
            string? text = ReadUnicodeText()?.Trim();
            return string.IsNullOrEmpty(text) ? null : ClipboardItem.FromText(text);
        }

        byte[]? image = ReadImage();
        return image is null ? null : ClipboardItem.FromImage(image);
    }

    private bool IsMarkedPrivate()
    {
        if (_formatExcludeFromMonitoring != 0 && NativeMethods.IsClipboardFormatAvailable(_formatExcludeFromMonitoring))
            return true;
        if (IsDwordFormatZero(_formatCanIncludeInHistory)) return true;
        if (IsDwordFormatZero(_formatCanUploadToCloud)) return true;
        return false;
    }

    private static bool IsDwordFormatZero(uint format)
    {
        if (format == 0 || !NativeMethods.IsClipboardFormatAvailable(format)) return false;

        IntPtr handle = GetClipboardDataChecked(format);
        if (handle == IntPtr.Zero) return false;

        // Lock first, size second: a locked block cannot be freed under us (see ReadUnicodeText).
        IntPtr ptr = NativeMethods.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return false;
        try
        {
            if (NativeMethods.GlobalSize(handle) < sizeof(int)) return false;
            return Marshal.ReadInt32(ptr) == 0;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static unsafe string? ReadUnicodeText()
    {
        IntPtr handle = GetClipboardDataChecked(NativeMethods.CF_UNICODETEXT);
        if (handle == IntPtr.Zero) return null;

        // Lock BEFORE GlobalSize: if the clipboard content is replaced between GetClipboardData
        // and GlobalLock, the block is freed under us and probing it in GlobalSize fails heap
        // validation (the 0xC0000374 deaths). A locked block cannot be freed under us.
        IntPtr ptr = NativeMethods.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            ulong sizeBytes = NativeMethods.GlobalSize(handle);

            // Bounded by the allocation size as well as the cap, in case the terminator is missing.
            int maxChars = (int)Math.Min(sizeBytes / 2, (ulong)MaxTextChars);
            char* chars = (char*)ptr;
            int length = 0;
            while (length < maxChars && chars[length] != '\0') length++;
            return new string(chars, 0, length);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private byte[]? ReadImage()
    {
        byte[]? png = _formatPng != 0 && NativeMethods.IsClipboardFormatAvailable(_formatPng)
            ? ReadClipboardBytes(_formatPng)
            : null;

        uint dibFormat = NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_DIBV5) ? NativeMethods.CF_DIBV5
            : NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_DIB) ? NativeMethods.CF_DIB
            : 0;
        return ClipboardImageConverter.SelectPngOrDib(png,
            () => dibFormat == 0 ? null : ReadClipboardBytes(dibFormat));
    }

    private static byte[]? ReadClipboardBytes(uint format)
    {
        if (format == 0) return null;
        IntPtr handle = GetClipboardDataChecked(format);
        if (handle == IntPtr.Zero) return null;

        // Lock before size (see ReadUnicodeText). This keeps both the optional PNG and DIB fallback
        // bounded while copying clipboard-owned memory into this helper process.
        IntPtr ptr = NativeMethods.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;

        byte[]? bytes = null;
        try
        {
            ulong size = NativeMethods.GlobalSize(handle);
            if (size >= 40 && size <= ClipboardImageConverter.MaxImageBytes)
            {
                bytes = new byte[(int)size];
                Marshal.Copy(ptr, bytes, 0, bytes.Length);
            }
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
        return bytes;
    }

    /// <summary>
    /// GetClipboardData that reports a lost clipboard lock. WM_CLIPBOARDUPDATE can arrive while the writer's own
    /// CloseClipboard is still finishing; our OpenClipboard then succeeds, but the writer's tail end drops the lock,
    /// so every read fails with ERROR_CLIPBOARD_NOT_OPEN even though IsClipboardFormatAvailable still says yes.
    /// Closing and reopening gets a clean lock.
    /// </summary>
    private static IntPtr GetClipboardDataChecked(uint format)
    {
        IntPtr handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero && Marshal.GetLastPInvokeError() == ErrorClipboardNotOpen)
            throw new ClipboardLockLostException();
        return handle;
    }

    private sealed class ClipboardLockLostException : Exception;

    /// <summary>
    /// Opens the clipboard with retries (another app may hold it briefly). Returns false if it stays busy.
    /// </summary>
    private static bool TryOpenClipboard(IntPtr owner)
    {
        for (int attempt = 1; attempt <= OpenAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(owner)) return true;
            if (attempt < OpenAttempts) Thread.Sleep(OpenRetryDelayMs);
        }
        return false;
    }

    /// <summary>
    /// Replaces the clipboard content with the given formats and records the resulting sequence number, so the
    /// update that our own write triggers is ignored. Safe to call from any thread.
    /// </summary>
    private bool WriteClipboard(params (uint Format, byte[] Data)[] formats)
    {
        Interlocked.Increment(ref _suppressDepth);
        try
        {
            for (int attempt = 1; attempt <= WriteAttempts; attempt++)
            {
                if (TryWriteOnce(formats)) return true;
                if (attempt < WriteAttempts) Thread.Sleep(OpenRetryDelayMs);
            }
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref _suppressDepth);
        }
    }

    private bool TryWriteOnce((uint Format, byte[] Data)[] formats)
    {
        // Serialize writes with local reads. The external reader uses its own process and OS clipboard lock.
        lock (_clipboardIoGate) return TryWriteOnceLocked(formats);
    }

    private bool TryWriteOnceLocked((uint Format, byte[] Data)[] formats)
    {
        // Our window becomes the clipboard owner, which the owner check then recognises as ours.
        IntPtr owner;
        try { owner = _window?.Handle ?? IntPtr.Zero; }
        catch (ObjectDisposedException) { owner = IntPtr.Zero; }
        if (!TryOpenClipboard(owner)) return false;

        try
        {
            if (!NativeMethods.EmptyClipboard()) return false;

            foreach (var (format, data) in formats)
            {
                IntPtr memory = AllocGlobal(data);
                if (memory == IntPtr.Zero) return false;

                // On success the system owns the memory. On failure it is ours to free.
                if (NativeMethods.SetClipboardData(format, memory) == IntPtr.Zero)
                {
                    NativeMethods.GlobalFree(memory);
                    return false;
                }
            }

            // Read while the clipboard is still open, so no other writer can slip in between.
            uint sequence = NativeMethods.GetClipboardSequenceNumber();
            lock (_state)
            {
                _ownSequence = sequence;
            }
            return true;
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    private static IntPtr AllocGlobal(byte[] data)
    {
        IntPtr memory = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (nuint)data.Length);
        if (memory == IntPtr.Zero) return IntPtr.Zero;

        IntPtr ptr = NativeMethods.GlobalLock(memory);
        if (ptr == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(memory);
            return IntPtr.Zero;
        }

        Marshal.Copy(data, 0, ptr, data.Length);
        NativeMethods.GlobalUnlock(memory);
        return memory;
    }

    private void RaiseItemCaptured(ClipboardItem item)
    {
        try
        {
            ItemCaptured?.Invoke(this, item);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "ItemCaptured handler threw.");
        }
    }
}
