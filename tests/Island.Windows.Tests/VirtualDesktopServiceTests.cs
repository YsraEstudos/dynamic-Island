using System.Diagnostics;
using Island.Windows.VirtualDesktops;

namespace Island.Windows.Tests;

public sealed class VirtualDesktopServiceTests
{
    [Theory]
    [InlineData(10, 0, 26300, true)]
    [InlineData(10, 0, 26100, false)]
    [InlineData(10, 0, 22631, false)]
    [InlineData(10, 0, 26301, false)]
    [InlineData(6, 3, 26300, false)]
    public void Only_the_verified_windows_build_enables_the_interface(int major, int minor, int build, bool expected)
    {
        Assert.Equal(expected, VirtualDesktopBuildGate.IsSupported(major, minor, build));
    }

    [Fact]
    public void An_unsupported_build_turns_the_feature_off_without_blocking_or_throwing()
    {
        using var service = new WindowsVirtualDesktopService(logger: null, supported: false);
        var watch = Stopwatch.StartNew();

        Assert.False(service.IsAvailable);
        Assert.Empty(service.GetDesktops());
        Assert.Null(service.GetCurrentDesktopId());
        Assert.False(service.SwitchTo(Guid.NewGuid()));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), "unsupported builds must return immediately");
    }

    [Fact]
    public void Thread_runs_posted_work_in_order_and_Stop_drains_the_queue()
    {
        var order = new List<int>();
        var thread = new VirtualDesktopThread(logger: null);
        thread.Start();

        for (int i = 0; i < 50; i++)
        {
            int value = i;
            Assert.True(thread.Post(() => order.Add(value)));
        }
        thread.Stop();

        Assert.Equal(Enumerable.Range(0, 50), order);
    }

    [Fact]
    public void Thread_survives_a_failing_action_and_rejects_post_after_Stop()
    {
        bool ran = false;
        var thread = new VirtualDesktopThread(logger: null);
        thread.Start();

        thread.Post(() => throw new InvalidOperationException("test failure"));
        thread.Post(() => ran = true);
        thread.Stop();

        Assert.True(ran);
        Assert.False(thread.Post(() => { }));
        thread.Stop();   // idempotent
    }

    [Fact]
    public void Thread_Stop_without_Start_does_not_throw()
    {
        var thread = new VirtualDesktopThread(logger: null);

        thread.Stop();

        Assert.False(thread.Post(() => { }));
    }
}
