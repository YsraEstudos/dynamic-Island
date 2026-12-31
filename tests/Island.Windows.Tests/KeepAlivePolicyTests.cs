using Island.Windows.Guardian;

namespace Island.Windows.Tests;

public sealed class KeepAlivePolicyTests
{
    [Fact]
    public void TryParseArguments_AcceptsValidInvocation()
    {
        bool ok = KeepAlivePolicy.TryParseArguments(["--keepalive", "1234", "keepalive-stop.flag"], out int pid, out string path);
        Assert.True(ok);
        Assert.Equal(1234, pid);
        Assert.True(Path.IsPathFullyQualified(path));
    }

    [Theory]
    [InlineData("--guardian", "1234", "stop.flag")]
    [InlineData("--keepalive", "0", "stop.flag")]
    [InlineData("--keepalive", "-5", "stop.flag")]
    [InlineData("--keepalive", "abc", "stop.flag")]
    [InlineData("--keepalive", "1234", "")]
    public void TryParseArguments_RejectsInvalidInvocation(string arg0, string arg1, string arg2)
    {
        Assert.False(KeepAlivePolicy.TryParseArguments([arg0, arg1, arg2], out _, out _));
    }

    [Fact]
    public void ShouldRelaunch_OnlyWhenParentGoneAndNotStopped()
    {
        Assert.True(KeepAlivePolicy.ShouldRelaunch(parentAlive: false, stopRequested: false));
        Assert.False(KeepAlivePolicy.ShouldRelaunch(parentAlive: true, stopRequested: false));
        Assert.False(KeepAlivePolicy.ShouldRelaunch(parentAlive: false, stopRequested: true));
        Assert.False(KeepAlivePolicy.ShouldRelaunch(parentAlive: true, stopRequested: true));
    }

    [Fact]
    public void ShouldExit_FollowsStopSentinel()
    {
        Assert.True(KeepAlivePolicy.ShouldExit(stopRequested: true));
        Assert.False(KeepAlivePolicy.ShouldExit(stopRequested: false));
    }
}
