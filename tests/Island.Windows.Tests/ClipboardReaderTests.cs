using Island.App.Shell;

namespace Island.Windows.Tests;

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
}
