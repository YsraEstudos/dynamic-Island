using Island.App.Shell;
using Island.Core.Clipboard;
using Xunit.Abstractions;

namespace Island.Windows.Tests;

public sealed class ClipboardCaptureQueueTests(ITestOutputHelper output)
{
    private const int ImageBytes = 25 * 1024 * 1024;

    [Fact]
    public async Task Stalled_consumer_bounds_image_bytes_and_keeps_text_order_and_newest_image()
    {
        ClipboardItem firstImage = Image(1);
        ClipboardItem middleImage = Image(2);
        ClipboardItem newestImage = Image(3);
        ClipboardItem beforeText = ClipboardItem.FromText("before");
        ClipboardItem afterText = ClipboardItem.FromText("after");

        // Reproduce the former ContinueWith chain with the same captured input sizes and a stalled first image.
        var oldStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long oldPendingBytes = 0;
        long oldInFlightBytes = 0;
        Task oldChain = Task.CompletedTask;

        void AppendOld(ClipboardItem item)
        {
            long imageBytes = GetImageBytes(item);
            Interlocked.Add(ref oldPendingBytes, imageBytes);
            oldChain = oldChain.ContinueWith(async _ =>
            {
                Interlocked.Add(ref oldPendingBytes, -imageBytes);
                Interlocked.Add(ref oldInFlightBytes, imageBytes);
                if (ReferenceEquals(item, firstImage))
                {
                    oldStarted.TrySetResult(true);
                    await releaseOld.Task;
                }
                Interlocked.Add(ref oldInFlightBytes, -imageBytes);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }

        AppendOld(firstImage);
        try
        {
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AppendOld(beforeText);
            AppendOld(middleImage);
            AppendOld(afterText);
            AppendOld(newestImage);
            long oldPipelineBytes = Volatile.Read(ref oldPendingBytes) + Volatile.Read(ref oldInFlightBytes);
            Assert.Equal(3L * ImageBytes, oldPipelineBytes);
            output.WriteLine($"Legacy continuation chain: pending {Volatile.Read(ref oldPendingBytes):N0} B, " +
                             $"in flight {Volatile.Read(ref oldInFlightBytes):N0} B, total {oldPipelineBytes:N0} B.");
        }
        finally
        {
            releaseOld.TrySetResult(true);
        }
        await oldChain.WaitAsync(TimeSpan.FromSeconds(5));

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = new List<ClipboardItem>();
        var processedGate = new object();
        await using var queue = new ClipboardCaptureQueue(async item =>
        {
            if (ReferenceEquals(item, firstImage))
            {
                started.TrySetResult(true);
                await release.Task;
            }

            lock (processedGate) processed.Add(item);
        });

        try
        {
            Assert.True(queue.Enqueue(firstImage));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(queue.Enqueue(beforeText));
            Assert.True(queue.Enqueue(middleImage));
            Assert.True(queue.Enqueue(afterText));
            Assert.True(queue.Enqueue(newestImage));

            Assert.Equal(ImageBytes, queue.InFlightImageBytes);
            Assert.Equal(ImageBytes, queue.PendingImageBytes);
            Assert.Equal(2L * ImageBytes, queue.PipelineImageBytes);
            Assert.True(queue.PipelineImageBytes <= ClipboardCaptureQueue.ImageByteBudget);
            Assert.Equal(3, queue.PendingItemCount);
            Assert.Equal(1, queue.DroppedImageCount);
            output.WriteLine($"Bounded queue: pending {queue.PendingImageBytes:N0} B, " +
                             $"in flight {queue.InFlightImageBytes:N0} B, total {queue.PipelineImageBytes:N0} B, " +
                             $"dropped older images {queue.DroppedImageCount}.");
        }
        finally
        {
            release.TrySetResult(true);
        }

        await queue.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));
        lock (processedGate)
        {
            Assert.Collection(processed,
                item => Assert.Same(firstImage, item),
                item => Assert.Same(beforeText, item),
                item => Assert.Same(afterText, item),
                item => Assert.Same(newestImage, item));
        }
    }

    [Fact]
    public async Task Queue_keeps_draining_after_a_processor_failure()
    {
        var processed = new List<string?>();
        var errors = 0;
        await using var queue = new ClipboardCaptureQueue(item =>
        {
            if (item.Text == "fails") throw new InvalidOperationException("fixture failure");
            processed.Add(item.Text);
            return Task.CompletedTask;
        }, _ => errors++);

        Assert.True(queue.Enqueue(ClipboardItem.FromText("fails")));
        Assert.True(queue.Enqueue(ClipboardItem.FromText("kept")));
        await queue.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, errors);
        Assert.Equal(new[] { "kept" }, processed);
    }

    private static ClipboardItem Image(byte marker)
    {
        byte[] bytes = GC.AllocateUninitializedArray<byte>(ImageBytes);
        bytes[0] = marker;
        return ClipboardItem.FromImage(bytes);
    }

    private static long GetImageBytes(ClipboardItem item) =>
        item.Kind == ClipboardKind.Image ? item.ImageBytes?.LongLength ?? 0 : 0;
}
