using System.Runtime.InteropServices;
using Island.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Input;

internal interface IKeyboardHook : IDisposable
{
    bool Start(Action<KeyboardInputEvent> callback, Func<bool> readInitialState, Action<bool> applyInitialState);
}

/// <summary>Owns the low-level hook on a dedicated message-loop thread.</summary>
internal sealed class WindowsKeyboardHook : IKeyboardHook
{
    private readonly object _gate = new();
    private readonly ILogger? _logger;
    private readonly KeyboardHookNativeMethods.LowLevelKeyboardProc _hookProc;
    private readonly Func<IMessageWindowHost> _createThread;
    private readonly Func<IntPtr> _installNativeHook;
    private readonly Func<IntPtr, bool> _uninstallNativeHook;

    private IMessageWindowHost? _thread;
    private Action<KeyboardInputEvent>? _callback;
    private IntPtr _hook;
    // Bumped whenever the owning thread is replaced or disposed. Queued work from an abandoned thread carries
    // an old generation and refuses to install a hook or touch _hook.
    private long _generation;
    private bool _disposed;

    public WindowsKeyboardHook(ILogger? logger = null) : this(logger, createThread: null, installNativeHook: null, uninstallNativeHook: null)
    {
    }

    internal WindowsKeyboardHook(ILogger? logger, Func<IMessageWindowHost>? createThread,
        Func<IntPtr>? installNativeHook, Func<IntPtr, bool>? uninstallNativeHook)
    {
        _logger = logger;
        _hookProc = HookProc;
        _createThread = createThread ?? (() => new MessageWindowThread("CapsLockHook", onMessage: null, logger: logger));
        _installNativeHook = installNativeHook ?? InstallNativeHook;
        _uninstallNativeHook = uninstallNativeHook ?? (hook => KeyboardHookNativeMethods.UnhookWindowsHookEx(hook));
    }

    public bool Start(Action<KeyboardInputEvent> callback, Func<bool> readInitialState, Action<bool> applyInitialState)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(readInitialState);
        ArgumentNullException.ThrowIfNull(applyInitialState);

        // A previous start may have left a dead/timeout thread behind without a hook; replace it instead of
        // reusing a dead window (or claiming success from a stale handle).
        IMessageWindowHost? deadThread = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_hook != IntPtr.Zero) return true;
            if (_thread is not null && _thread.Handle == IntPtr.Zero)
            {
                deadThread = _thread;
                _thread = null;
                ++_generation;
            }
        }
        deadThread?.Dispose();

        IMessageWindowHost thread;
        long generation;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_hook != IntPtr.Zero) return true;

            if (_thread is null)
            {
                var created = _createThread();
                if (!created.Start())
                {
                    created.Dispose();
                    return false;
                }
                _thread = created;
            }

            _callback = callback;
            thread = _thread;
            generation = ++_generation;
        }

        bool installed;
        try
        {
            // Seed and install on the same ready message thread. No hook callback can run between these actions.
            installed = thread.Invoke(() =>
            {
                lock (_gate)
                {
                    if (_disposed || generation != _generation) return false;
                }
                applyInitialState(readInitialState());
                return InstallHook(generation);
            });
        }
        catch (Exception ex)
        {
            TryLogDebug(ex, "Starting the Caps Lock low-level hook failed.");
            installed = false;
        }

        if (installed)
        {
            lock (_gate)
            {
                if (!_disposed && generation == _generation && _hook != IntPtr.Zero) return true;
            }
            installed = false;
        }

        IMessageWindowHost? failedThread = null;
        lock (_gate)
        {
            if (generation == _generation)
            {
                _callback = null;
                failedThread = _thread;
                _thread = null;
                ++_generation; // invalidate any queued work on the abandoned thread
            }
        }
        failedThread?.Dispose();
        return false;
    }

    private IntPtr InstallNativeHook()
    {
        IntPtr module = NativeMethods.GetModuleHandleW(null);
        if (module == IntPtr.Zero)
        {
            _logger?.LogWarning("GetModuleHandleW failed while installing the Caps Lock hook (error {Error}).",
                Marshal.GetLastPInvokeError());
            return IntPtr.Zero;
        }

        IntPtr hook = KeyboardHookNativeMethods.SetWindowsHookExW(
            KeyboardHookNativeMethods.WhKeyboardLl,
            _hookProc,
            module,
            0);
        if (hook == IntPtr.Zero)
        {
            _logger?.LogWarning("SetWindowsHookExW for Caps Lock failed (error {Error}).", Marshal.GetLastPInvokeError());
        }
        return hook;
    }

    private bool InstallHook(long generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return false;
            if (_hook != IntPtr.Zero) return true;
        }

        IntPtr hook = _installNativeHook();
        if (hook == IntPtr.Zero) return false;

        bool accepted;
        lock (_gate)
        {
            accepted = !_disposed && generation == _generation && _hook == IntPtr.Zero;
            if (accepted) _hook = hook;
        }
        if (accepted) return true;

        // The thread timed out, was disposed or was superseded while SetWindowsHookExW was running: do not leak
        // the hook on a condemned thread.
        try { _uninstallNativeHook(hook); }
        catch (Exception ex) { TryLogDebug(ex, "Discarding a stale Caps Lock hook failed."); }
        return false;
    }

    private IntPtr HookProc(int code, UIntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && lParam != IntPtr.Zero && IsKeyboardMessage(wParam))
            {
                var data = Marshal.PtrToStructure<KeyboardHookNativeMethods.KbdLlHookStruct>(lParam);
                if (data.VkCode == CapsLockConstants.VkCapital)
                {
                    Action<KeyboardInputEvent>? callback = Volatile.Read(ref _callback);
                    callback?.Invoke(new KeyboardInputEvent(
                        data.VkCode,
                        (data.Flags & KeyboardHookNativeMethods.LlkhfUp) != 0,
                        (data.Flags & KeyboardHookNativeMethods.LlkhfInjected) != 0));
                }
            }
        }
        catch (Exception ex)
        {
            // A native hook must never let managed exceptions cross the callback boundary.
            TryLogDebug(ex, "Caps Lock low-level hook callback failed.");
        }

        // Always preserve the hook chain, including malformed or unhandled events.
        try { return KeyboardHookNativeMethods.CallNextHookEx(IntPtr.Zero, code, wParam, lParam); }
        catch (Exception ex)
        {
            TryLogDebug(ex, "CallNextHookEx for Caps Lock failed.");
            return IntPtr.Zero;
        }
    }

    private void TryLogDebug(Exception exception, string message)
    {
        try { _logger?.LogDebug(exception, message); }
        catch { /* Diagnostics must not cross the native callback boundary. */ }
    }

    private static bool IsKeyboardMessage(UIntPtr message) =>
        message.ToUInt32() is KeyboardHookNativeMethods.WmKeyDown
            or KeyboardHookNativeMethods.WmSysKeyDown
            or KeyboardHookNativeMethods.WmKeyUp
            or KeyboardHookNativeMethods.WmSysKeyUp;

    public void Dispose()
    {
        IMessageWindowHost? thread;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _callback = null;
            ++_generation;
            thread = _thread;
            _thread = null;
        }

        if (thread is null)
        {
            UninstallHook();
            return;
        }

        bool uninstalled;
        try
        {
            uninstalled = thread.Invoke(UninstallHook);
        }
        catch (Exception ex)
        {
            uninstalled = false;
            TryLogDebug(ex, "Stopping the Caps Lock low-level hook failed.");
        }
        if (!uninstalled)
        {
            // A timed-out message-thread invocation may leave the native handle behind. UnhookWindowsHookEx
            // is safe to call from the owner process while the thread is being stopped.
            try { UninstallHook(); }
            catch (Exception ex) { TryLogDebug(ex, "Fallback cleanup of the Caps Lock hook failed."); }
        }
        thread.Dispose();
    }

    private bool UninstallHook()
    {
        IntPtr hook;
        lock (_gate)
        {
            hook = _hook;
            _hook = IntPtr.Zero;
        }
        if (hook == IntPtr.Zero) return true;
        try { return _uninstallNativeHook(hook); }
        catch (Exception ex)
        {
            TryLogDebug(ex, "Unhooking the Caps Lock low-level hook failed.");
            return false;
        }
    }
}

internal static class WindowsCapsLockStateReader
{
    public static bool Read() => (KeyboardHookNativeMethods.GetKeyState((int)CapsLockConstants.VkCapital) & 1) != 0;
}

internal static class KeyboardHookNativeMethods
{
    public const int WhKeyboardLl = 13;
    public const uint WmKeyDown = 0x0100;
    public const uint WmKeyUp = 0x0101;
    public const uint WmSysKeyDown = 0x0104;
    public const uint WmSysKeyUp = 0x0105;
    public const uint LlkhfInjected = 0x00000010;
    public const uint LlkhfUp = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    public struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate IntPtr LowLevelKeyboardProc(int code, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    public static extern IntPtr SetWindowsHookExW(int hookType, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", EntryPoint = "CallNextHookEx", SetLastError = true)]
    public static extern IntPtr CallNextHookEx(IntPtr hook, int code, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "UnhookWindowsHookEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll", EntryPoint = "GetKeyState")]
    public static extern short GetKeyState(int virtualKey);
}
