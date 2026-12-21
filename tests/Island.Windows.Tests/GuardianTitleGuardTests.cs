using Island.Windows.Focus;
using Island.Windows.Guardian;
using Island.Windows.Interop;

namespace Island.Windows.Tests;

public sealed class GuardianTitleGuardTests
{
    [Fact]
    public void Partial_hook_failure_is_not_success_and_is_retried_for_only_the_missing_hook()
    {
        int foregroundAttempts = 0;
        int nameAttempts = 0;
        int detached = 0;
        int nextHook = 100;
        bool failName = true;

        var guard = new GuardianTitleGuard(
            log: null,
            attachHook: eventType =>
            {
                if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
                {
                    foregroundAttempts++;
                    return new IntPtr(nextHook++);
                }
                if (eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
                {
                    nameAttempts++;
                    return failName ? IntPtr.Zero : new IntPtr(nextHook++);
                }
                return IntPtr.Zero;
            },
            detachHook: _ => detached++);

        using (guard)
        {
            guard.SetMode(SiteGuardMode.All);

            // One hook installed is not success, and the installed foreground hook is kept.
            Assert.False(guard.HooksReady);
            Assert.Equal(1, foregroundAttempts);
            Assert.Equal(0, detached);

            failName = false;
            guard.EvaluateForeground();   // the next guardian poll retries the missing name-change hook

            Assert.True(guard.HooksReady);
            Assert.Equal(1, foregroundAttempts);   // only the missing hook was retried
            Assert.True(nameAttempts >= 2);
            Assert.Equal(0, detached);
        }

        Assert.Equal(2, detached);
    }
}
