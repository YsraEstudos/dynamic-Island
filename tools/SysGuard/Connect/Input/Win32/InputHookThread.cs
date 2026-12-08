using System.Runtime.InteropServices;

namespace SysGuard.Connect;

/// <summary>Mensagem de mouse entregue pelo hook de baixo nível.</summary>
internal enum HookMouseMessage
{
    Other = 0,
    Move = 0x0200,
    LeftDown = 0x0201,
    LeftUp = 0x0202,
    RightDown = 0x0204,
    RightUp = 0x0205,
    MiddleDown = 0x0207,
    MiddleUp = 0x0208,
    Wheel = 0x020A,
    HWheel = 0x020E,
    XDown = 0x020B,
    XUp = 0x020C,
}

internal readonly record struct HookMouseEvent(int X, int Y, HookMouseMessage Message, int WheelDelta,
    bool Injected, int XButton = 0)
{
    public static HookMouseEvent FromNative(int x, int y, HookMouseMessage message, uint mouseData, bool injected)
    {
        int highWord = (int)(mouseData >> 16);
        return message switch
        {
            HookMouseMessage.Wheel or HookMouseMessage.HWheel => new(x, y, message, unchecked((short)highWord), injected),
            HookMouseMessage.XDown or HookMouseMessage.XUp => new(x, y, message, 0, injected, highWord),
            _ => new(x, y, message, 0, injected),
        };
    }
}

internal readonly record struct HookKeyEvent(int VirtualKey, int ScanCode, bool Down, bool Extended, bool Injected);

/// <summary>
/// Ganchos <c>WH_MOUSE_LL</c> e <c>WH_KEYBOARD_LL</c> numa thread própria com laço de mensagens — é o
/// que a plataforma exige para hook de baixo nível. O callback devolve <c>1</c> para **engolir** o evento,
/// e por padrão (<paramref name="dryRun"/>) ele **nunca** engole: serve para observar sem travar o mouse
/// de ninguém.
///
/// Regra de ouro: nada de trabalho pesado no callback (o Windows remove hook que passa de ~300 ms); ele
/// só olha o struct, decide com uma função rápida e volta.
/// </summary>
internal sealed class InputHookThread : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;
    private const uint WmQuit = 0x0012;
    private const uint LlmhfInjected = 0x00000001;
    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;

    private readonly Func<HookMouseEvent, bool>? _onMouse;
    private readonly Func<HookKeyEvent, bool>? _onKey;
    private readonly bool _dryRun;
    private readonly object _gate = new();

    // As delegacias têm que viver enquanto o hook existir, senão o GC coleta e o callback morre.
    private readonly LowLevelHookProc _mouseProc;
    private readonly LowLevelHookProc _keyProc;

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private long _suppressed;
    private bool _running;
    private bool _disposed;

    public InputHookThread(
        Func<HookMouseEvent, bool>? onMouse = null,
        Func<HookKeyEvent, bool>? onKey = null,
        bool dryRun = true)
    {
        _onMouse = onMouse;
        _onKey = onKey;
        _dryRun = dryRun;
        _mouseProc = MouseProc;
        _keyProc = KeyProc;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _running;
        }
    }

    public bool IsDryRun => _dryRun;

    public long SuppressedEvents => Interlocked.Read(ref _suppressed);

    public bool Start(out string? error)
    {
        error = null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running) return true;

            var started = new ManualResetEventSlim(false);
            string? startError = null;

            _thread = new Thread(() =>
            {
                try
                {
                    _threadId = GetCurrentThreadId();
                    IntPtr module = GetModuleHandle(null);

                    _mouseHook = _onMouse is null ? IntPtr.Zero : SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
                    _keyHook = _onKey is null ? IntPtr.Zero : SetWindowsHookEx(WhKeyboardLl, _keyProc, module, 0);

                    if (_onMouse is not null && _mouseHook == IntPtr.Zero)
                    {
                        startError = "não foi possível instalar o hook de mouse (erro " + Marshal.GetLastWin32Error() + ")";
                        started.Set();
                        return;
                    }

                    if (_onKey is not null && _keyHook == IntPtr.Zero)
                    {
                        startError = "não foi possível instalar o hook de teclado (erro " + Marshal.GetLastWin32Error() + ")";
                        started.Set();
                        return;
                    }

                    _running = true;
                    started.Set();

                    while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref message);
                        DispatchMessage(ref message);
                    }
                }
                catch (Exception ex)
                {
                    startError ??= ex.Message;
                    started.Set();
                }
                finally
                {
                    _running = false;
                    if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
                    if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
                    _mouseHook = IntPtr.Zero;
                    _keyHook = IntPtr.Zero;
                }
            })
            {
                IsBackground = true,
                Name = "Guardion-InputHook",
            };

            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            if (!started.Wait(TimeSpan.FromSeconds(5)))
            {
                error = "hook de input não iniciou";
                return false;
            }

            if (startError is not null)
            {
                error = startError;
                ConnectLog.Warn("Connect: " + startError);
                return false;
            }

            ConnectLog.Info("Connect: hook de input ativo" + (_dryRun ? " (dry-run, sem engolir eventos)." : "."));
            return true;
        }
    }

    public void Stop()
    {
        Thread? thread;

        lock (_gate)
        {
            if (!_running) return;
            thread = _thread;
            _running = false;
        }

        try
        {
            if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Thread já saiu.
        }

        try
        {
            thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch (ThreadStateException)
        {
            // Nunca começou.
        }

        ConnectLog.Info("Connect: hook de input parado.");
    }

    private IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return CallNextHookEx(_mouseHook, code, wParam, lParam);

        try
        {
            var data = Marshal.PtrToStructure<MouseHookStruct>(lParam);
            bool injected = (data.Flags & LlmhfInjected) != 0;
            var message = (HookMouseMessage)(int)wParam;

            if (!injected && !_dryRun && _onMouse is not null)
            {
                bool swallow = _onMouse(HookMouseEvent.FromNative(data.Point.X, data.Point.Y, message, data.MouseData, injected));
                if (swallow)
                {
                    Interlocked.Increment(ref _suppressed);
                    return new IntPtr(1);
                }
            }
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: hook de mouse lançou.", ex);
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private IntPtr KeyProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return CallNextHookEx(_keyHook, code, wParam, lParam);

        try
        {
            var data = Marshal.PtrToStructure<KeyboardHookStruct>(lParam);
            bool injected = (data.Flags & LlkhfInjected) != 0;

            if (!injected && !_dryRun && _onKey is not null)
            {
                var keyEvent = new HookKeyEvent(
                    (int)data.VirtualKey,
                    (int)data.ScanCode,
                    (data.Flags & LlkhfUp) == 0,
                    (data.Flags & LlkhfExtended) != 0,
                    injected);

                if (_onKey(keyEvent))
                {
                    Interlocked.Increment(ref _suppressed);
                    return new IntPtr(1);
                }
            }
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: hook de teclado lançou.", ex);
        }

        return CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private delegate IntPtr LowLevelHookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookStruct
    {
        public Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookStruct
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Hwnd;
        public uint Msg;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelHookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
