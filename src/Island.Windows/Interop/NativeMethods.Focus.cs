using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Island.Windows.Interop;

/// <summary>Window title and minimize declarations used by the browser site guard.</summary>
internal static partial class NativeMethods
{
    public const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    public const int OBJID_CLIENT = -4;
    public const int SW_MINIMIZE = 6;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_GETTEXT = 0x000D;
    public const uint WM_GETTEXTLENGTH = 0x000E;
    public const uint SMTO_ABORTIFHUNG = 0x0002;

    private const uint WindowTextTimeoutMs = 200;
    private const int MaxWindowTitleChars = 4096;

    [return: MarshalAs(UnmanagedType.Bool)]
    public delegate bool EnumWindowCallback(IntPtr hwnd, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(IntPtr hwnd);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static partial IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    /// <summary>
    /// Asynchronous on purpose: the request is queued to the window's own thread, so a hung browser cannot
    /// stall the UI thread that is handling the hook.
    /// </summary>
    [LibraryImport("user32.dll", EntryPoint = "ShowWindowAsync")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindowAsync(IntPtr hwnd, int cmdShow);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint objectId, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out object? accessible);

    /// <summary>
    /// The browser's client root exposes the active page title, unlike a user-named window caption.
    /// Reads one property only: bookmarks, background tabs and page text are never searched.
    /// </summary>
    public static string? GetBrowserClientTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;

        object? accessible = null;
        try
        {
            var interfaceId = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71"); // IAccessible
            if (AccessibleObjectFromWindow(hwnd, unchecked((uint)OBJID_CLIENT), ref interfaceId, out accessible) < 0
                || accessible is null) return null;

            return accessible.GetType().InvokeMember("accName", BindingFlags.GetProperty, null, accessible,
                new object[] { CHILDID_SELF }) as string;
        }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or ArgumentException)
        {
            // Accessibility can disappear during navigation or when the browser closes.
            return null;
        }
        finally
        {
            if (accessible is not null && Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible);
        }
    }

    /// <summary>
    /// Reads a window title without blocking on a hung cross-process window: WM_GETTEXT/WM_GETTEXTLENGTH are sent
    /// with SendMessageTimeout and a short timeout. Returns an empty string when the window has none, no longer
    /// exists, or does not answer in time.
    /// </summary>
    public static unsafe string GetWindowTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;

        if (SendMessageTimeoutW(hwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero,
                SMTO_ABORTIFHUNG, WindowTextTimeoutMs, out IntPtr lengthResult) == IntPtr.Zero)
            return string.Empty;

        long reported = lengthResult.ToInt64();
        if (reported <= 0) return string.Empty;
        int length = (int)Math.Min(reported, MaxWindowTitleChars);

        // WM_GETTEXT writes a terminating NUL, so the buffer needs one slot more than the text.
        char[] buffer = new char[length + 1];
        fixed (char* text = buffer)
        {
            if (SendMessageTimeoutW(hwnd, WM_GETTEXT, (IntPtr)buffer.Length, (IntPtr)text,
                    SMTO_ABORTIFHUNG, WindowTextTimeoutMs, out IntPtr copiedResult) == IntPtr.Zero)
                return string.Empty;

            long reportedCopied = copiedResult.ToInt64();
            if (reportedCopied <= 0) return string.Empty;
            int copied = (int)Math.Min(reportedCopied, length);
            return new string(text, 0, copied);
        }
    }

    /// <summary>
    /// Window class name (for example <c>Chrome_WidgetWin_1</c>), or an empty string when it cannot be read. Gecko/IE
    /// classes identify a browser even when the executable was renamed; Chromium classes are shared with
    /// Electron/WebView2, so callers pair them with executable metadata (see <c>BlockedSites.IsBrowserWindow</c>).
    /// </summary>
    public static string GetWindowClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var buffer = new StringBuilder(256);
        int copied = GetClassName(hwnd, buffer, buffer.Capacity);
        return copied > 0 ? buffer.ToString(0, copied) : string.Empty;
    }
}
