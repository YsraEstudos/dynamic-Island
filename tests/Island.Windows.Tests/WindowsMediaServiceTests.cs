using Island.Windows.Media;

namespace Island.Windows.Tests;

public sealed class WindowsMediaServiceTests
{
    [Fact]
    public async Task InitializeAndDispose_DoNotThrow()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var service = new WindowsMediaService();

        await service.InitializeAsync(cts.Token);
        service.Dispose();
        service.Dispose();   // idempotent
    }

    [Fact]
    public async Task Controls_WithoutSession_DoNotThrow()
    {
        using var service = new WindowsMediaService();

        await service.PlayPauseAsync();
        await service.NextAsync();
        await service.PreviousAsync();
        await service.SeekAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Thumbnail_reader_accepts_a_stream_at_the_limit()
    {
        byte[] payload = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();

        byte[] result = await WindowsMediaService.ReadBoundedAsync(new MemoryStream(payload), 16, CancellationToken.None);

        Assert.Equal(payload, result);
    }

    [Fact]
    public async Task Thumbnail_reader_rejects_a_stream_past_the_limit_without_copying_it_all()
    {
        byte[] payload = new byte[17];

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WindowsMediaService.ReadBoundedAsync(new MemoryStream(payload), 16, CancellationToken.None));
    }

    [Fact]
    public async Task Thumbnail_reader_honours_cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMediaService.ReadBoundedAsync(new MemoryStream(new byte[8]), 16, cts.Token));
    }
}
