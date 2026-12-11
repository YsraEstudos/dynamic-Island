using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>Reutiliza uma STA para aplicar dados vindos da caixa de entrada do clipboard.</summary>
internal sealed class ClipboardWriter : IDisposable
{
    internal const long MaxImagePixels = 16L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed record WriteRequest(Func<bool> CanWrite, Func<bool> Write, TaskCompletionSource<bool> Result);

    private readonly object _gate = new();
    private BlockingCollection<WriteRequest>? _queue;
    private bool _disposed;

    public bool TrySetText(string text, Func<bool> canWrite, ClipboardRichText? rich = null) => TryWrite(canWrite, () =>
    {
        if (rich is null)
        {
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
        }
        else
        {
            var data = new DataObject();
            data.SetText(text, TextDataFormat.UnicodeText);
            data.SetData(rich.Format == "html" ? DataFormats.Html : DataFormats.Rtf, false, rich.Text);
            Clipboard.SetDataObject(data, copy: true);
        }
        return true;
    });

    public bool TrySetImage(byte[] png, Func<bool> canWrite)
    {
        if (!PngDimensionsAllowed(png)) return false;

        return TryWrite(canWrite, () =>
        {
            using var stream = new MemoryStream(png, writable: false);
            using var image = Image.FromStream(stream);
            if ((long)image.Width * image.Height > MaxImagePixels) return false;
            using var bitmap = new Bitmap(image);
            if (!canWrite()) return false;
            Clipboard.SetImage(bitmap);
            return true;
        });
    }

    public bool TrySetRich(string format, string content, Func<bool> canWrite)
    {
        if (format is not ("html" or "rtf") || string.IsNullOrEmpty(content)) return false;
        return TryWrite(canWrite, () =>
        {
            Clipboard.SetData(format == "html" ? DataFormats.Html : DataFormats.Rtf, content);
            return true;
        });
    }

    internal static bool PngDimensionsAllowed(ReadOnlySpan<byte> png)
    {
        if (png.Length < 24 || !png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || !png[12..16].SequenceEqual("IHDR"u8)) return false;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(png[16..20]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(png[20..24]);
        return width > 0 && height > 0 && (ulong)width * height <= MaxImagePixels;
    }

    private bool TryWrite(Func<bool> canWrite, Func<bool> write)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        lock (_gate)
        {
            if (_disposed) return false;
            _queue ??= StartWorker();
            var request = new WriteRequest(() => Environment.TickCount64 < deadline && canWrite(), write, result);
            if (!_queue.TryAdd(request)) return false;
        }
        return result.Task.Wait(Timeout) && result.Task.Result;
    }

    private static BlockingCollection<WriteRequest> StartWorker()
    {
        var queue = new BlockingCollection<WriteRequest>(1);
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var request in queue.GetConsumingEnumerable())
                {
                    bool written = false;
                    try
                    {
                        written = request.CanWrite() && request.Write();
                    }
                    catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException
                                                or InvalidOperationException)
                    {
                        // A caixa de entrada pode processar a próxima cópia após uma falha do Windows.
                    }
                    finally { request.Result.TrySetResult(written); }
                }
            }
            finally { queue.Dispose(); }
        })
        {
            IsBackground = true,
            Name = "Guardion-ClipboardWrite",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return queue;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _queue?.CompleteAdding();
            _queue = null;
        }
    }
}
