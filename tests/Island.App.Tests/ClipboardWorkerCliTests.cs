using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Island.Core.Clipboard;
using Island.Windows.Interop;

namespace Island.App.Tests;

/// <summary>
/// Drives the shipped DynamicIsland.exe in --clipboard-reader mode. Lives in the App test project because it
/// launches the app executable, which only the App test output carries.
/// </summary>
[Collection("System Clipboard")]
public sealed class ClipboardWorkerCliTests
{
    [Fact]
    public async Task ClipboardWorker_CapturesPublicText_AndIgnoresPrivateAndStaleCopies()
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DynamicIsland.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("--clipboard-reader");
        start.ArgumentList.Add("0");
        // The pre-fix executable takes this harmless mode and exits without a frame.
        start.ArgumentList.Add("--status");
        start.ArgumentList.Add("--silent");

        using var worker = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            string text = "texto público de teste";
            Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + '\0'))));
            uint sequence = NativeMethods.GetClipboardSequenceNumber();
            Assert.Equal(text, (await ReadSnapshot<ClipboardItem>(1, sequence))?.Text);
            Assert.Equal(text, (await ReadSnapshot<JsonElement>(2, sequence)).GetProperty("Text").GetString());

            Assert.Null(await ReadSnapshot<ClipboardItem>(1, unchecked(sequence - 1)));
            Assert.Equal(JsonValueKind.Null, (await ReadSnapshot<JsonElement>(2, unchecked(sequence - 1))).ValueKind);

            uint privateFormat = NativeMethods.RegisterClipboardFormatW("CanIncludeInClipboardHistory");
            Assert.True(TrySetClipboard(
                (NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes("texto privado\0")),
                (privateFormat, new byte[sizeof(int)])));
            sequence = NativeMethods.GetClipboardSequenceNumber();
            Assert.Null(await ReadSnapshot<ClipboardItem>(1, sequence));
            var privateCapture = await ReadSnapshot<JsonElement>(2, sequence);
            Assert.True(privateCapture.GetProperty("HasSecretMarker").GetBoolean());
            Assert.Equal(JsonValueKind.Null, privateCapture.GetProperty("Text").ValueKind);

            worker.StandardInput.Close();
            await worker.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, worker.ExitCode);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
        }

        async Task<T?> ReadSnapshot<T>(byte kind, uint sequence)
        {
            byte[] request = [kind, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(1), sequence);
            await worker.StandardInput.BaseStream.WriteAsync(request, timeout.Token);
            await worker.StandardInput.BaseStream.FlushAsync(timeout.Token);

            Stream output = worker.StandardOutput.BaseStream;
            var header = new byte[sizeof(int)];
            int headerBytes = await output.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, timeout.Token);
            Assert.Equal(header.Length, headerBytes);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            Assert.InRange(length, 1, 4096);
            var payload = new byte[length];
            await output.ReadExactlyAsync(payload, timeout.Token);
            return JsonSerializer.Deserialize<T>(payload);
        }
    }

    /// <summary>Writes the given formats to the clipboard from the test thread, with no owner window.</summary>
    private static bool TrySetClipboard(params (uint Format, byte[] Data)[] formats)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (!NativeMethods.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(20);
                continue;
            }

            try
            {
                if (!NativeMethods.EmptyClipboard()) return false;
                foreach (var (format, data) in formats)
                {
                    IntPtr memory = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (nuint)data.Length);
                    if (memory == IntPtr.Zero) return false;
                    IntPtr ptr = NativeMethods.GlobalLock(memory);
                    if (ptr == IntPtr.Zero)
                    {
                        NativeMethods.GlobalFree(memory);
                        return false;
                    }
                    Marshal.Copy(data, 0, ptr, data.Length);
                    NativeMethods.GlobalUnlock(memory);
                    if (NativeMethods.SetClipboardData(format, memory) == IntPtr.Zero)
                    {
                        NativeMethods.GlobalFree(memory);
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                NativeMethods.CloseClipboard();
            }
        }
        return false;
    }
}
