using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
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
/// </summary>
internal sealed class ClipboardReader(ILogger<ClipboardReader> log) : IDisposable
{
    private const string Mode = "--clipboard-reader";
    private const byte History = 1;
    private const byte Connect = 2;
    private const int MaxFrameBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private const long FailedSequenceCooldownMs = 1000;

    private readonly object _gate = new();
    private Process? _worker;
    private uint? _failedSequence;
    private long _failedAtTick;
    private bool _disposed;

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
                    log.LogWarning("Clipboard reader stopped (exit code {ExitCode}); restarting.", ended.ExitCode);
                    StopWorker();
                }

                _worker ??= StartWorker();
                T? result = ExchangeAsync<T>(_worker, request, sequence).WaitAsync(ReadTimeout).GetAwaiter().GetResult();
                _failedSequence = null;
                return result;
            }
            catch (Exception ex) when (ex is IOException or JsonException or TimeoutException
                                            or Win32Exception or InvalidOperationException)
            {
                _failedSequence = sequence;
                _failedAtTick = Environment.TickCount64;
                int? exitCode = _worker is { HasExited: true } ended ? ended.ExitCode : null;
                log.LogWarning(ex, "Clipboard reader failed (exit code {ExitCode}); skipping this copy.", exitCode);
                StopWorker();
                return null;
            }
        }
    }

    internal static bool ShouldSkipFailedSequence(uint? failedSequence, long failedAtTick, uint sequence, long nowTick) =>
        failedSequence == sequence && nowTick - failedAtTick < FailedSequenceCooldownMs;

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
                        payload = JsonSerializer.SerializeToUtf8Bytes(history.ReadSnapshot(sequence, ownerPid));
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
            }
        }
        catch (IOException)
        {
            // The interface closed its pipe or exited while a response was in progress.
            return 0;
        }

        return 0;
    }

    private void StopWorker()
    {
        Process? worker = _worker;
        _worker = null;
        if (worker is null) return;

        using (worker)
        {
            try
            {
                if (!worker.HasExited) worker.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                log.LogDebug(ex, "Could not stop the clipboard reader.");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopWorker();
        }
    }
}
