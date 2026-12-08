using System.Runtime.InteropServices;

namespace SysGuard.Connect;

/// <summary>
/// Injeção real de input pelo <c>SendInput</c>. Move em coordenadas absolutas do desktop virtual (o
/// receptor só conhece a fração do monitor), pressiona botões por flag e teclas por **scancode** (não
/// por caractere, para não depender de layout de teclado).
///
/// Tudo sai com <c>dwExtraInfo</c> próprio: o hook ignora o que tem a marca, então não há eco do input
/// que nós mesmos injetamos. <see cref="ReleaseAll"/> solta só o que esta instância pressionou.
/// </summary>
internal sealed class Win32InputSink : IInputSink, IDisposable
{
    /// <summary>Marca em <c>dwExtraInfo</c> para o hook reconhecer (e ignorar) o input injetado.</summary>
    public static readonly UIntPtr InjectionMarker = unchecked((UIntPtr)0x47434F4Eu); // 'GCON'

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseXDown = 0x0080;
    private const uint MouseXUp = 0x0100;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint MouseAbsolute = 0x8000;

    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyScanCode = 0x0008;

    private const int XButton1 = 0x0001;
    private const int XButton2 = 0x0002;

    private readonly InjectedInputState _state = new();
    private readonly bool _dryRun;

    public Win32InputSink(bool dryRun = false) => _dryRun = dryRun;

    /// <summary>True quando nada é realmente injetado (diagnóstico e selftest).</summary>
    public bool IsDryRun => _dryRun;

    public int PendingKeys => _state.KeyCount;

    public int PendingButtons => _state.ButtonCount;

    public void Move(double relativeX, double relativeY)
    {
        var (x, y) = InputCoordinates.ToAbsolute(relativeX, relativeY);
        RequireSent(SendMouse(MouseMove | MouseAbsolute | MouseVirtualDesk, x, y, 0), "mover o cursor");
    }

    public void Button(InjectButton button, bool down)
    {
        (uint flag, int data) = button switch
        {
            InjectButton.Left => (down ? MouseLeftDown : MouseLeftUp, 0),
            InjectButton.Right => (down ? MouseRightDown : MouseRightUp, 0),
            InjectButton.Middle => (down ? MouseMiddleDown : MouseMiddleUp, 0),
            InjectButton.X1 => (down ? MouseXDown : MouseXUp, XButton1),
            InjectButton.X2 => (down ? MouseXDown : MouseXUp, XButton2),
            _ => (0u, 0),
        };

        if (flag == 0) return;
        RequireSent(SendMouse(flag, 0, 0, data), "enviar o botão do mouse");
        if (down) _state.ButtonDown(button);
        else _state.ButtonUp(button);
    }

    public void Key(int scanCode, bool down, bool extended)
    {
        uint flags = KeyScanCode;
        if (extended) flags |= KeyExtended;
        if (!down) flags |= KeyUp;

        RequireSent(SendKeyboard(flags, (ushort)(scanCode & 0xFF)), "enviar a tecla");
        if (down) _state.KeyDown(scanCode, extended);
        else _state.KeyUp(scanCode, extended);
    }

    public void Wheel(int delta, bool horizontal) =>
        RequireSent(SendMouse(horizontal ? MouseHWheel : MouseWheel, 0, 0, delta), "enviar a rolagem");

    public void ReleaseAll()
    {
        foreach (var release in _state.TakeReleaseAll())
        {
            if (release.IsKey)
            {
                uint flags = KeyScanCode | KeyUp;
                if (release.Extended) flags |= KeyExtended;
                SendKeyboard(flags, (ushort)(release.ScanCode & 0xFF));
                continue;
            }

            uint buttonFlag = release.Button switch
            {
                InjectButton.Left => MouseLeftUp,
                InjectButton.Right => MouseRightUp,
                InjectButton.Middle => MouseMiddleUp,
                InjectButton.X1 => MouseXUp,
                InjectButton.X2 => MouseXUp,
                _ => 0u,
            };

            int data = release.Button switch
            {
                InjectButton.X1 => XButton1,
                InjectButton.X2 => XButton2,
                _ => 0,
            };

            if (buttonFlag != 0) SendMouse(buttonFlag, 0, 0, data);
        }
    }

    /// <summary>Ao descartar, solta tudo que esta instância ainda segura — nunca deixa tecla presa.</summary>
    public void Dispose() => ReleaseAll();

    private static void RequireSent(bool sent, string operation)
    {
        if (!sent) throw new IOException("O Windows não conseguiu " + operation + " (erro " + Marshal.GetLastPInvokeError() + ")");
    }

    private bool SendMouse(uint flags, int dx, int dy, int data)
    {
        if (_dryRun) return true;

        var input = new Input
        {
            Type = InputMouse,
            Data = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = data,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = InjectionMarker,
                },
            },
        };

        return SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    }

    private bool SendKeyboard(uint flags, ushort scanCode)
    {
        if (_dryRun) return true;

        var input = new Input
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = scanCode,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = InjectionMarker,
                },
            },
        };

        return SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public int MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
