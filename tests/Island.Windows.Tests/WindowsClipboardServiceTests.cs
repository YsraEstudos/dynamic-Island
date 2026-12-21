using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Island.Core.Clipboard;
using Island.Windows.Clipboard;
using Island.Windows.Interop;

namespace Island.Windows.Tests;

/// <summary>
/// These tests use the real system clipboard. Everything lives in one class so xunit runs them one at a time.
/// On a headless machine where the clipboard cannot be opened, the tests that need it return early.
/// </summary>
[Collection("System Clipboard")]
public sealed class WindowsClipboardServiceTests
{
    [Fact]
    public void Start_And_Dispose_DoNotThrow()
    {
        var ex = Record.Exception(() =>
        {
            var service = new WindowsClipboardService();
            service.Start();
            service.Start();    // idempotent
            service.Dispose();
            service.Dispose();  // idempotent
        });

        Assert.Null(ex);
    }

    [Fact]
    public void SetText_DoesNotRaise_ItemCaptured()
    {
        using var service = new WindowsClipboardService();
        var captured = new List<ClipboardItem>();
        service.ItemCaptured += (_, item) => { lock (captured) captured.Add(item); };
        service.Start();

        string sentinel = "island-self-write-" + Guid.NewGuid();
        service.SetText(sentinel);
        Thread.Sleep(800);   // long enough for WM_CLIPBOARDUPDATE to arrive

        lock (captured)
        {
            Assert.DoesNotContain(captured, item => item.Text == sentinel);
        }
    }

    [Fact]
    public async Task ExternalTextCopy_RaisesItemCaptured_WithinTimeout()
    {
        using var service = new WindowsClipboardService();
        var seen = new TaskCompletionSource<ClipboardItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        string text = "island-external-" + Guid.NewGuid();
        service.ItemCaptured += (_, item) =>
        {
            if (item.Text == text) seen.TrySetResult(item);
        };
        service.Start();

        if (!TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + '\0'))))
            return;   // clipboard unavailable: nothing to verify

        Task finished = await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromMilliseconds(1500)));
        Assert.Same(seen.Task, finished);
        ClipboardItem item = await seen.Task;
        Assert.Equal(ClipboardKind.Text, item.Kind);
    }

    [Fact]
    public async Task ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured()
    {
        string secret = "island-secret-" + Guid.NewGuid();
        string normal = "island-normal-" + Guid.NewGuid();
        var gate = new CaptureGate();
        using var service = new WindowsClipboardService(capture: gate.Capture);
        var captured = new ConcurrentQueue<ClipboardItem>();
        var normalCaptured = new TaskCompletionSource<ClipboardItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ItemCaptured += (_, item) =>
        {
            captured.Enqueue(item);
            if (item.Text == normal) normalCaptured.TrySetResult(item);
        };
        service.Start();

        // A password manager's copy: text plus the "exclude from monitoring" marker format. The injected capture
        // delegate models the marker by returning null for the secret's sequence.
        uint excludeFormat = NativeMethods.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
        Assert.True(TrySetClipboard(
                (NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(secret + '\0')),
                (excludeFormat, new byte[] { 0 })),
            "Could not write the secret clipboard copy.");
        uint secretSequence = NativeMethods.GetClipboardSequenceNumber();
        Task secretProcessed = gate.Register(secretSequence, item: null);
        await secretProcessed.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(captured, item => item.Text == secret);

        // Control: a normal copy afterwards is captured, so the silence above is not just a dead listener.
        Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(normal + '\0'))),
            "Could not write the control clipboard copy.");
        uint normalSequence = NativeMethods.GetClipboardSequenceNumber();
        Assert.NotEqual(secretSequence, normalSequence);
        await gate.Register(normalSequence, ClipboardItem.FromText(normal));

        ClipboardItem item = await normalCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(normal, item.Text);
        Assert.DoesNotContain(captured, candidate => candidate.Text == secret);
    }

    [Fact]
    public void ReadSnapshot_IgnoresExcludedFormat_AndReadsNormalCopy()
    {
        using var service = new WindowsClipboardService();
        uint excludeFormat = NativeMethods.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
        string secret = "island-secret-snapshot-" + Guid.NewGuid();
        Assert.True(TrySetClipboard(
                (NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(secret + '\0')),
                (excludeFormat, new byte[] { 0 })),
            "Could not write the secret clipboard copy.");
        uint secretSequence = NativeMethods.GetClipboardSequenceNumber();
        Assert.Null(service.ReadSnapshot(secretSequence, 0));

        string normal = "island-normal-snapshot-" + Guid.NewGuid();
        Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(normal + '\0'))),
            "Could not write the normal clipboard copy.");
        uint normalSequence = NativeMethods.GetClipboardSequenceNumber();
        ClipboardItem? item = service.ReadSnapshot(normalSequence, 0);
        Assert.NotNull(item);
        Assert.Equal(normal, item.Text);
    }

    [Fact]
    public void ReadSnapshot_RetriesWhenTheFirstOpenAttemptsFail()
    {
        string text = "island-busy-" + Guid.NewGuid();
        Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + '\0'))),
            "Could not seed the clipboard.");
        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        int attempts = 0;
        using var service = new WindowsClipboardService(
            logger: null, capture: null, captureEnabled: null,
            openClipboard: owner =>
            {
                if (Interlocked.Increment(ref attempts) <= 2) return false;   // clipboard held by another app
                return NativeMethods.OpenClipboard(owner);
            });

        ClipboardItem? item = service.ReadSnapshot(sequence, 0);

        Assert.True(attempts >= 3, $"Expected retries after a busy open, got {attempts} open attempt(s).");
        Assert.NotNull(item);
        Assert.Equal(text, item.Text);
    }

    [Fact]
    public void ReadSnapshot_ReturnsNullWhenSequenceChangesDuringTheRetryWindow()
    {
        string oldText = "island-old-" + Guid.NewGuid();
        string newText = "island-new-" + Guid.NewGuid();
        Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(oldText + '\0'))),
            "Could not seed the clipboard.");
        uint oldSequence = NativeMethods.GetClipboardSequenceNumber();
        int attempts = 0;
        using var service = new WindowsClipboardService(
            logger: null, capture: null, captureEnabled: null,
            openClipboard: owner =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    // Another copy replaces the content while the first open fails.
                    Assert.True(TrySetClipboard((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(newText + '\0'))));
                    return false;
                }
                return NativeMethods.OpenClipboard(owner);
            });

        Assert.Null(service.ReadSnapshot(oldSequence, 0));
        Assert.Equal(1, attempts);
    }

    private sealed class CaptureGate
    {
        private readonly object _gate = new();
        private readonly Dictionary<uint, (ClipboardItem? Item, TaskCompletionSource Processed)> _responses = new();

        public Task Register(uint sequence, ClipboardItem? item)
        {
            lock (_gate)
            {
                var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _responses[sequence] = (item, processed);
                Monitor.PulseAll(_gate);
                return processed.Task;
            }
        }

        public ClipboardItem? Capture(uint sequence)
        {
            (ClipboardItem? Item, TaskCompletionSource Processed) response;
            lock (_gate)
            {
                // The WM_CLIPBOARDUPDATE can arrive before the test has read the sequence and registered the
                // response for it; wait for that registration instead of sleeping or guessing.
                long deadline = Environment.TickCount64 + 5000;
                while (!_responses.TryGetValue(sequence, out response))
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        throw new TimeoutException($"Capture for clipboard sequence {sequence} was not registered.");
                    Monitor.Wait(_gate, (int)Math.Min(remaining, int.MaxValue));
                }
            }
            response.Processed.TrySetResult();
            return response.Item;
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
