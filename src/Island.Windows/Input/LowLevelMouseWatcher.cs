using System.Runtime.InteropServices;
using Island.Windows.Interop;

namespace Island.Windows.Input;

/// <summary>
/// Owns a global low-level mouse hook on a dedicated message thread, independent of the WPF dispatcher.
/// The message thread stays alive across <see cref="Stop"/> / <see cref="Start"/> cycles and is destroyed only on <see cref="Dispose"/>,
/// avoiding thread creation and Win32 window registration latency on every open/close cycle.
/// </summary>
public sealed class LowLevelMouseWatcher : IDisposable
{
    private readonly Action<int, int> _clicked;
    private readonly HookProcDelegate _callback;
    private readonly object _gate = new();
    private MessageWindowThread? _thread;
    private IntPtr _hook;
    private volatile bool _enabled;
    private bool _disposed;

    public LowLevelMouseWatcher(Action<int, int> clicked)
    {
        _clicked = clicked;
        _callback = OnMouse;
    }

    /// <summary>Starts the dedicated message thread (if needed) and installs the hook.</summary>
    public bool Start()
    {
        MessageWindowThread? thread;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_hook != IntPtr.Zero)
            {
                _enabled = true;
                return true;
            }

            if (_thread is null)
            {
                thread = new MessageWindowThread("OutsideClick", null, null);
                if (!thread.Start())
                {
                    thread.Dispose();
                    return false;
                }
                _thread = thread;
            }
            else
            {
                thread = _thread;
            }

            bool installed = thread.Invoke(() =>
            {
                if (_hook != IntPtr.Zero) return true;
                _hook = SetWindowsHookEx(14, _callback, NativeMethods.GetModuleHandleW(null), 0);
                return _hook != IntPtr.Zero;
            });

            _enabled = installed;
            return installed;
        }
    }

    /// <summary>Removes the hook while keeping the dedicated message thread ready for instant reuse.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _enabled = false;
            MessageWindowThread? thread = _thread;
            if (thread is null || _hook == IntPtr.Zero) return;
            thread.Invoke(() =>
            {
                if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                return true;
            });
        }
    }

    /// <summary>Removes the hook and destroys the dedicated message thread.</summary>
    public void Dispose()
    {
        MessageWindowThread? thread;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            thread = _thread;
            _thread = null;
            if (thread is not null && _hook != IntPtr.Zero)
            {
                thread.Invoke(() =>
                {
                    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                    return true;
                });
            }
        }
        thread?.Dispose();
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && _enabled && (int)message is 0x0201 or 0x0204 or 0x0207 or 0x020B)
        {
            var point = Marshal.PtrToStructure<MouseData>(data);
            try { _clicked(point.X, point.Y); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Mouse notification failed: {0}", ex); }
        }
        return CallNextHookEx(_hook, code, message, data);
    }

    private delegate IntPtr HookProcDelegate(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int X, Y; public uint Mouse, Flags, Time; public UIntPtr Extra; }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int type, HookProcDelegate callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
}
