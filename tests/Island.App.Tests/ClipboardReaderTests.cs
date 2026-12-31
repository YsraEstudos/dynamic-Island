using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using Island.App.Shell;
using Microsoft.Extensions.Logging.Abstractions;

namespace Island.App.Tests;

public sealed class ClipboardReaderTests
{
    [Fact]
    public void Failed_sequence_is_skipped_only_during_the_short_cooldown()
    {
        Assert.True(ClipboardReader.ShouldSkipFailedSequence(failedSequence: 7, failedAtTick: 1000, sequence: 7, nowTick: 1200));
        Assert.False(ClipboardReader.ShouldSkipFailedSequence(failedSequence: 7, failedAtTick: 1000, sequence: 8, nowTick: 1200));
        Assert.False(ClipboardReader.ShouldSkipFailedSequence(failedSequence: 7, failedAtTick: 1000, sequence: 7, nowTick: 3000));
        Assert.False(ClipboardReader.ShouldSkipFailedSequence(failedSequence: null, failedAtTick: 0, sequence: 7, nowTick: 100));
    }

    [Fact]
    public void CompressBmpToPng_Shrinks_Uncompressed_Bmp_And_Passes_NonBmp_Through()
    {
        byte[] bmp;
        using (var bitmap = new Bitmap(256, 256, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bitmap))
        using (var ms = new MemoryStream())
        {
            g.Clear(Color.CornflowerBlue);
            bitmap.Save(ms, ImageFormat.Bmp);
            bmp = ms.ToArray();
        }

        byte[] compressed = ClipboardReader.CompressBmpToPng(bmp);
        Assert.True(compressed.Length < bmp.Length);
        Assert.Equal((byte)0x89, compressed[0]);
        Assert.Equal((byte)'P', compressed[1]);
        Assert.Equal((byte)'N', compressed[2]);
        Assert.Equal((byte)'G', compressed[3]);

        byte[] nonBmp = [1, 2, 3, 4];
        Assert.Same(nonBmp, ClipboardReader.CompressBmpToPng(nonBmp));
    }

    [Fact]
    public async Task Worker_Exits_After_Idle_Timeout()
    {
        static Process StartTestWorker()
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DynamicIsland.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            start.ArgumentList.Add("--clipboard-reader");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return Process.Start(start)!;
        }

        using var reader = new ClipboardReader(NullLogger<ClipboardReader>.Instance, TimeSpan.FromMilliseconds(200), StartTestWorker);
        Assert.False(reader.HasWorker);

        _ = reader.ReadHistory(0);
        Assert.True(reader.HasWorker);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (reader.HasWorker && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.False(reader.HasWorker);
    }
}
