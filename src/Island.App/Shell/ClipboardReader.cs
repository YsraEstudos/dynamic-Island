using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Island.Core.Clipboard;
using Island.Windows.Clipboard;
using Microsoft.Extensions.Logging;
using SysGuard.Connect;

namespace Island.App.Shell;

/// <summary>
/// Keeps reads of Windows-owned clipboard memory out of the interface process. Both consumers
/// use one STA child, so a failed native read drops that copy and another copy can start a new child.
/// The worker exits automatically after an idle period so it does not stay resident between copies.
/// </summary>
internal sealed class ClipboardReader : IDisposable
{
    private const string Mode = "--clipboard-reader";
    private const byte History = 1;
    private const byte Connect = 2;
    private const int MaxFrameBytes = 64 * 1024 * 1024;
    private const int LargePayloadBytes = 1024 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(30);
    private const int GracefulStopWaitMs = 500;
    private const long FailedSequenceCooldownMs = 1000;

    private readonly ILogger<ClipboardReader> _log;
    private readonly TimeSpan _idleTimeout;
    private readonly Func<Process> _startWorker;
    private readonly System.Threading.Timer _idleTimer;
    private readonly object _gate = new();
    private Process? _worker;
    private uint? _failedSequence;
    private long _failedAtTick;
    private bool _disposed;

    public ClipboardReader(ILogger<ClipboardReader> log)
        : this(log, DefaultIdleTimeout, StartWorker)
    {
    }

    internal ClipboardReader(ILogger<ClipboardReader> log, TimeSpan idleTimeout, Func<Process>? startWorker = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : Timeout.InfiniteTimeSpan;
        _startWorker = startWorker ?? StartWorker;
        _idleTimer = new System.Threading.Timer(_ => OnIdleTimeout(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal bool HasWorker
    {
        get
        {
            lock (_gate) return _worker is { HasExited: false };
        }
    }

    public ClipboardItem? ReadHistory(uint sequence) => Read<ClipboardItem>(History, sequence);

    public ClipboardCapture? ReadConnect(int sequence) => Read<ClipboardCapture>(Connect, unchecked((uint)sequence));

    private T? Read<T>(byte request, uint sequence) where T : class
    {
        lock (_gate)
        {
            if (_disposed) return null;
            // A failure is remembered only briefly for the same sequence: a new copy (different sequence) or a
            // retry after the cooldown must start a fresh worker instead of staying blocked forever.
            if (ShouldSkipFailedSequence(_failedSequence, _failedAtTick, sequence, Environment.TickCount64)) return null;

            try
            {
                if (_worker is { HasExited: true } ended)
                {
                    _log.LogWarning("Clipboard reader stopped (exit code {ExitCode}); restarting.", ended.ExitCode);
                    StopWorker(graceful: false);
                }

                // Pause idle shutdown while a read is in flight.
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _worker ??= _startWorker();
                T? result = ExchangeAsync<T>(_worker, request, sequence).WaitAsync(ReadTimeout).GetAwaiter().GetResult();
                _failedSequence = null;
                ResetIdleTimerLocked();
                return result;
            }
            catch (Exception ex) when (ex is IOException or JsonException or TimeoutException
                                            or Win32Exception or InvalidOperationException)
            {
                _failedSequence = sequence;
                _failedAtTick = Environment.TickCount64;
                int? exitCode = _worker is { HasExited: true } ended ? ended.ExitCode : null;
                _log.LogWarning(ex, "Clipboard reader failed (exit code {ExitCode}); skipping this copy.", exitCode);
                StopWorker(graceful: false);
                return null;
            }
        }
    }

    private void ResetIdleTimerLocked()
    {
        if (!_disposed && _worker is not null && _idleTimeout != Timeout.InfiniteTimeSpan)
            _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
    }

    private void OnIdleTimeout()
    {
        lock (_gate)
        {
            if (_disposed || _worker is null) return;
            StopWorker(graceful: true);
        }
    }

    internal static bool ShouldSkipFailedSequence(uint? failedSequence, long failedAtTick, uint sequence, long nowTick) =>
        failedSequence == sequence && nowTick - failedAtTick < FailedSequenceCooldownMs;

    /// <summary>
    /// Compresses an uncompressed BMP image to PNG without loading WPF (uses System.Drawing), so the
    /// IPC payload and main-process LOH allocations stay small. Returns the input unchanged if not BMP
    /// or if PNG is not smaller.
    /// </summary>
    internal static byte[] CompressBmpToPng(byte[] bytes)
    {
        if (bytes.Length <= 54 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M') return bytes;

        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var bitmap = new Bitmap(input);
            using var output = new MemoryStream();
            bitmap.Save(output, ImageFormat.Png);
            return output.Length > 0 && output.Length < bytes.Length ? output.ToArray() : bytes;
        }
        catch (Exception)
        {
            return bytes;
        }
    }

    private static Process StartWorker()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(Mode);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the clipboard reader.");
    }

    private static async Task<T?> ExchangeAsync<T>(Process worker, byte kind, uint sequence)
    {
        byte[] request = [kind, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(1), sequence);

        Stream input = worker.StandardInput.BaseStream;
        await input.WriteAsync(request).ConfigureAwait(false);
        await input.FlushAsync().ConfigureAwait(false);

        Stream output = worker.StandardOutput.BaseStream;
        var header = new byte[sizeof(int)];
        await output.ReadExactlyAsync(header).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
            throw new IOException("Invalid clipboard response length.");

        var payload = new byte[length];
        await output.ReadExactlyAsync(payload).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload);
    }

    public static int? RunIfRequested(string[] args)
    {
        if (args.Length == 0 || args[0] != Mode) return null;
        if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int ownerPid))
            return 2;

        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        using var history = new WindowsClipboardService();
        var sequenceBytes = new byte[sizeof(uint)];
        var header = new byte[sizeof(int)];

        try
        {
            int kind;
            while ((kind = input.ReadByte()) != -1)
            {
                input.ReadExactly(sequenceBytes);
                uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(sequenceBytes);
                byte[] payload;
                switch (kind)
                {
                    case History:
                        ClipboardItem? item = history.ReadSnapshot(sequence, ownerPid);
                        if (item is { Kind: ClipboardKind.Image, ImageBytes: { } imageBytes })
                            item = item with { ImageBytes = CompressBmpToPng(imageBytes) };
                        payload = JsonSerializer.SerializeToUtf8Bytes(item);
                        break;
                    case Connect:
                        payload = JsonSerializer.SerializeToUtf8Bytes(
                            sequence == unchecked((uint)WindowsClipboardWatcher.CurrentSequence)
                                ? WindowsClipboardWatcher.ReadCapture()
                                : null);
                        break;
                    default:
                        return 2;
                }

                if (payload.Length > MaxFrameBytes) return 2;
                BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                output.Write(header);
                output.Write(payload);
                output.Flush();

                if (payload.Length > LargePayloadBytes)
                {
                    payload = [];
                    GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
                }
            }
        }
        catch (IOException)
        {
            // The interface closed its pipe or exited while a response was in progress.
            return 0;
        }

        return 0;
    }

    private void StopWorker(bool graceful)
    {
        _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Process? worker = _worker;
        _worker = null;
        if (worker is null) return;

        using (worker)
        {
            try
            {
                if (graceful && !worker.HasExited)
                {
                    try { worker.StandardInput.Close(); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                    if (worker.WaitForExit(GracefulStopWaitMs)) return;
                }

                if (!worker.HasExited) worker.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                _log.LogDebug(ex, "Could not stop the clipboard reader.");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer.Dispose();
            StopWorker(graceful: false);
        }
    }
}
