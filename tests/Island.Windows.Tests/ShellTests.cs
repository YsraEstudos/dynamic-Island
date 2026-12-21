using Island.Windows.Shell;

namespace Island.Windows.Tests;

public sealed class ShellTests
{
    [Fact]
    public void SingleInstanceGuard_SecondAcquireWithSameName_ReturnsNull()
    {
        string name = "island-test-" + Guid.NewGuid().ToString("N");

        using var first = SingleInstanceGuard.TryAcquire(name);
        using var second = SingleInstanceGuard.TryAcquire(name);

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void SingleInstanceGuard_ReacquiresAfterDispose()
    {
        string name = "island-test-" + Guid.NewGuid().ToString("N");

        var first = SingleInstanceGuard.TryAcquire(name);
        Assert.NotNull(first);
        first!.Dispose();

        using var again = SingleInstanceGuard.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void StartupRegistration_IsEnabled_DoesNotThrow()
    {
        // Read-only on purpose: writes would change the real user's startup entries.
        _ = StartupRegistration.IsEnabled();
    }

    [Fact]
    public void OverlayWindowService_WithNullHandle_IsNoOp()
    {
        OverlayWindowService.ApplyOverlayStyles(IntPtr.Zero);
        OverlayWindowService.KeepOnTop(IntPtr.Zero);
    }

    [Fact]
    public void OverlayWindowService_ExcludesTheWindowFromCapture()
    {
        IntPtr hwnd = CreateWindowExW(0, "STATIC", "island-test", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return;   // No interactive desktop in this test session.

        try
        {
            OverlayWindowService.ApplyOverlayStyles(hwnd);
            Assert.True(Island.Windows.Interop.NativeMethods.GetWindowDisplayAffinity(hwnd, out uint affinity));
            Assert.Equal(Island.Windows.Interop.NativeMethods.WDA_EXCLUDEFROMCAPTURE, affinity);
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
