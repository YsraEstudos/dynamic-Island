using Island.Windows.Input;
using Island.Windows.Interop;

namespace Island.Windows.Tests;

public sealed class WindowsKeyboardHookTests
{
    [Fact]
    public void Timed_out_start_does_not_install_on_the_condemned_thread()
    {
        var first = new FakeHost { TimeoutFirstInvoke = true };
        var second = new FakeHost();
        var hosts = new Queue<FakeHost>(new[] { first, second });
        int installs = 0;
        int uninstalls = 0;
        IntPtr uninstalled = IntPtr.Zero;
        var hook = new WindowsKeyboardHook(
            logger: null,
            createThread: () => hosts.Dequeue(),
            installNativeHook: () => new IntPtr(500 + ++installs),
            uninstallNativeHook: handle => { uninstalls++; uninstalled = handle; return true; });
        using var scope = hook;

        Assert.False(hook.Start(_ => { }, () => false, _ => { }));
        Assert.Equal(0, installs);
        Assert.Equal(1, first.DisposeCount);

        Assert.True(hook.Start(_ => { }, () => false, _ => { }));
        Assert.Equal(1, installs);
        Assert.Equal(1, second.StartCount);

        // The work item queued during the timed-out Invoke runs late on the abandoned thread: it belongs to an
        // old generation and must neither install a hook nor replace the live one.
        Assert.False(first.RunPending());
        Assert.Equal(1, installs);

        hook.Dispose();
        Assert.Equal(1, uninstalls);
        Assert.Equal(new IntPtr(501), uninstalled);
    }

    [Fact]
    public void Queued_work_running_after_timeout_and_dispose_does_not_install()
    {
        var host = new FakeHost { TimeoutFirstInvoke = true };
        int installs = 0;
        var hook = new WindowsKeyboardHook(
            logger: null,
            createThread: () => host,
            installNativeHook: () => new IntPtr(700 + ++installs),
            uninstallNativeHook: _ => true);

        Assert.False(hook.Start(_ => { }, () => false, _ => { }));
        hook.Dispose();

        Assert.False(host.RunPending());
        Assert.Equal(0, installs);
    }

    [Fact]
    public void Start_after_a_failed_native_install_creates_a_new_thread_and_installs_really()
    {
        var first = new FakeHost();
        var second = new FakeHost();
        var hosts = new Queue<FakeHost>(new[] { first, second });
        int installs = 0;
        var hook = new WindowsKeyboardHook(
            logger: null,
            createThread: () => hosts.Dequeue(),
            installNativeHook: () => ++installs == 1 ? IntPtr.Zero : new IntPtr(777),
            uninstallNativeHook: _ => true);
        using var scope = hook;

        Assert.False(hook.Start(_ => { }, () => false, _ => { }));
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(0, second.StartCount);

        Assert.True(hook.Start(_ => { }, () => false, _ => { }));
        Assert.Equal(1, second.StartCount);
        Assert.Equal(2, installs);
    }

    private sealed class FakeHost : IMessageWindowHost
    {
        private Func<bool>? _pending;

        public IntPtr Handle { get; set; } = new IntPtr(123);
        public bool StartResult { get; set; } = true;
        public bool TimeoutFirstInvoke { get; set; }
        public int StartCount { get; private set; }
        public int DisposeCount { get; private set; }

        public bool Start(int timeoutMs = 2000)
        {
            StartCount++;
            return StartResult;
        }

        public bool Invoke(Func<bool> func, int timeoutMs = 2000)
        {
            if (TimeoutFirstInvoke)
            {
                TimeoutFirstInvoke = false;
                _pending = func;
                return false;
            }
            return func();
        }

        public bool RunPending()
        {
            Func<bool>? pending = _pending;
            _pending = null;
            return pending?.Invoke() ?? false;
        }

        public void Dispose() => DisposeCount++;
    }
}
