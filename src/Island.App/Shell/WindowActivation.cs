using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Island.App.Shell;

/// <summary>
/// Traz para a frente uma janela aberta pela ilha. A ilha nunca ativa (<c>ShowActivated=False</c> / WS_EX_NOACTIVATE),
/// então um <c>Activate()</c> sozinho pode deixar a janela nova atrás do aplicativo em primeiro plano. O helper
/// se liga à thread em primeiro plano, pede o primeiro plano e, se o Windows ainda recusar, usa um topmost temporário.
/// </summary>
public static class WindowActivation
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;

    /// <summary>Brings a visible window to the foreground and gives it keyboard focus.</summary>
    public static void BringToFront(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!window.IsVisible) return;

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            window.Focus();
            return;
        }

        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        uint currentThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = AttachThreadInput(currentThread, foregroundThread, true);
            }

            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);

            if (GetForegroundWindow() != hwnd)
            {
                // The foreground lock only lets the foreground process take focus unless the window is briefly topmost.
                SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
                SetForegroundWindow(hwnd);
                if (!window.Topmost)
                {
                    SetWindowPos(hwnd, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
                }
            }
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        window.Activate();
        window.Focus();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
