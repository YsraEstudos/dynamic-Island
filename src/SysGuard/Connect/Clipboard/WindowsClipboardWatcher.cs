using System.Runtime.InteropServices;
using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Escuta o clipboard do Windows por evento (<c>AddClipboardFormatListener</c>) numa janela de
/// mensagens em thread própria — nada de polling. Só <b>lê</b>: nunca escreve no clipboard, e com o
/// recurso desligado ninguém chama <c>Start</c>. A leitura usa retry curto porque o clipboard pode
/// estar aberto por outro processo no instante do evento.
///
/// A janela é criada com Win32 puro (<c>"STATIC"</c> + subclass) de propósito: usar `NativeWindow`
/// aqui registrava classe do WinForms nesta thread e a janela principal estourava com
/// "Class already exists" (Win32 1410).
/// </summary>
internal sealed class WindowsClipboardWatcher : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const int WmStopListening = 0x8000 + 1;
    private const int WmCapture = 0x8000 + 2;
    private const int CfUnicodeText = 13;
    private const int CfBitmap = 2;
    private const int CfDib = 8;
    private const int MaxTextChars = ClipboardProtocol.MaxInlineChars;
    private const int GwlWndProc = -4;

    private readonly object _gate = new();
    private readonly Func<bool> _shouldCapture;
    private readonly Func<int, ClipboardCapture?> _readClipboard;
    private bool _capturePending;
    private Thread? _thread;
    private IntPtr _window;
    private WndProcDelegate? _wndProc;   // mantido vivo enquanto a janela existir
    private IntPtr _originalWndProc;
    private bool _running;
    private bool _disposed;

    /// <summary>Disparado na thread do watcher a cada atualização do clipboard.</summary>
    public event Action<ClipboardCapture>? Updated;

    public bool IsListening { get; private set; }

    public WindowsClipboardWatcher(Func<bool>? shouldCapture = null, Func<int, ClipboardCapture?>? readClipboard = null)
    {
        _shouldCapture = shouldCapture ?? (() => true);
        _readClipboard = readClipboard ?? (_ => ReadCapture());
    }

    internal static int CurrentSequence => GetClipboardSequenceNumber();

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
                IntPtr window = IntPtr.Zero;

                try
                {
                    _wndProc = WindowProc;
                    window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (window == IntPtr.Zero)
                    {
                        startError = "não foi possível criar a janela de mensagens (erro " + Marshal.GetLastWin32Error() + ")";
                        started.Set();
                        return;
                    }

                    IntPtr callback = Marshal.GetFunctionPointerForDelegate(_wndProc);
                    _originalWndProc = IntPtr.Size == 8
                        ? SetWindowLongPtr(window, GwlWndProc, callback)
                        : new IntPtr(SetWindowLong(window, GwlWndProc, callback.ToInt32()));
                    if (_originalWndProc == IntPtr.Zero)
                    {
                        startError = "não foi possível instalar a função de janela (erro " + Marshal.GetLastWin32Error() + ")";
                        started.Set();
                        return;
                    }
                    _window = window;

                    if (!AddClipboardFormatListener(window))
                    {
                        startError = "AddClipboardFormatListener falhou (erro " + Marshal.GetLastWin32Error() + ")";
                        _window = IntPtr.Zero;
                        started.Set();
                        return;
                    }

                    IsListening = true;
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
                    IsListening = false;
                    _window = IntPtr.Zero;
                    if (window != IntPtr.Zero) DestroyWindow(window);
                    _originalWndProc = IntPtr.Zero;
                    _wndProc = null;
                }
            })
            {
                IsBackground = true,
                Name = "Guardion-Clipboard",
            };

            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            if (!started.Wait(TimeSpan.FromSeconds(5)))
            {
                error = "watcher de clipboard não iniciou";
                return false;
            }

            if (startError is not null)
            {
                error = startError;
                ConnectLog.Warn("Connect: watcher de clipboard não iniciou: " + startError);
                return false;
            }

            _running = true;
            ConnectLog.Info("Connect: watcher de clipboard ativo.");
            return true;
        }
    }

    public void Stop()
    {
        Thread? thread;
        IntPtr window;

        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            thread = _thread;
            window = _window;
            _thread = null;
        }

        if (window != IntPtr.Zero)
        {
            try
            {
                PostMessage(window, WmStopListening, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Janela já destruída.
            }
        }

        try
        {
            thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch (ThreadStateException)
        {
            // Thread que nunca começou.
        }

        ConnectLog.Info("Connect: watcher de clipboard parado.");
    }

    /// <summary>
    /// Só para teste/selftest: força o mesmo caminho de uma atualização real, sem tocar no clipboard.
    /// </summary>
    internal bool ForceUpdate()
    {
        IntPtr window = _window;
        if (window == IntPtr.Zero) return false;

        return PostMessage(window, WmClipboardUpdate, IntPtr.Zero, IntPtr.Zero);
    }

    private IntPtr WindowProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmClipboardUpdate)
        {
            if (!_capturePending)
                _capturePending = PostMessage(window, WmCapture, IntPtr.Zero, IntPtr.Zero);
            return IntPtr.Zero;
        }

        if (message == WmCapture)
        {
            _capturePending = false;
            OnClipboardUpdate();
            return IntPtr.Zero;
        }

        if (message == WmStopListening)
        {
            _capturePending = false;
            RemoveClipboardFormatListener(window);
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return CallWindowProc(_originalWndProc, window, message, wParam, lParam);
    }

    private void OnClipboardUpdate()
    {
        try
        {
            if (!_shouldCapture()) return;
            var capture = _readClipboard(CurrentSequence);
            if (capture is not null && capture.Sequence == CurrentSequence && _shouldCapture()) Updated?.Invoke(capture);
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: falha ao ler o clipboard.", ex);
        }
    }

    /// <summary>Lê a foto do clipboard. Devolve erro em vez de lançar quando está ocupado.</summary>
    internal static ClipboardCapture ReadCapture()
    {
        int sequence = GetClipboardSequenceNumber();

        if (!TryOpenClipboard())
            return new ClipboardCapture(sequence, null, false, false, "clipboard ocupado por outro processo");

        string? text;
        string? html;
        string? rtf;
        ClipboardMarks marks;
        bool hasImage;

        try
        {
            var formats = EnumerateFormatNames();
            var values = ReadValueFormats(formats);
            marks = ClipboardFormatClassifier.Classify(formats, name => values.TryGetValue(name, out int value) ? value : null);

            if (marks.HasExclusionMarker || marks.HasSecretMarker)
                return new ClipboardCapture(sequence, null, marks.HasExclusionMarker, marks.HasSecretMarker, null);
            text = ReadText();
            html = ReadFormatString("HTML Format", utf8: true);
            rtf = ReadFormatString("Rich Text Format", utf8: false);
            hasImage = formats.Contains("PNG")
                       || formats.Contains("DeviceIndependentBitmap")
                       || IsClipboardFormatAvailable(CfDib)
                       || IsClipboardFormatAvailable(CfBitmap);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            return new ClipboardCapture(sequence, null, false, false, ex.Message);
        }
        finally
        {
            CloseClipboard();
        }

        // Imagem só quando não há texto: o texto é o caso comum e mais barato de mandar. `Clipboard.GetImage`
        // exige STA — fora da thread do watcher (teste, chamada avulsa) nem tenta.
        bool sta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
        byte[]? png = hasImage && string.IsNullOrEmpty(text) && string.IsNullOrEmpty(html) && string.IsNullOrEmpty(rtf)
            && sequence == CurrentSequence && sta ? TryReadImagePng() : null;

        return new ClipboardCapture(sequence, text, marks.HasExclusionMarker, marks.HasSecretMarker, null, png, html, rtf);
    }

    /// <summary>Lê a imagem do clipboard como PNG. Devolve null (sem exceção) quando não há ou é grande demais.</summary>
    private static byte[]? TryReadImagePng()
    {
        try
        {
            using var image = System.Windows.Forms.Clipboard.GetImage();
            if (image is null || (long)image.Width * image.Height > ClipboardWriter.MaxImagePixels) return null;

            using var stream = new MemoryStream();
            image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            if (stream.Length == 0 || stream.Length > ClipboardProtocol.MaxOfferedImageBytes) return null;
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException
                                      or InvalidOperationException or ThreadStateException)
        {
            return null;
        }
    }

    private static bool TryOpenClipboard(int attempts = 5)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(10);
        }

        return false;
    }

    private static HashSet<string> EnumerateFormatNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        uint format = 0;

        while (true)
        {
            format = EnumClipboardFormats(format);
            if (format == 0) break;

            var name = GetFormatName(format);
            if (name is not null) names.Add(name);
        }

        return names;
    }

    private static Dictionary<string, int> ReadValueFormats(HashSet<string> formats)
    {
        var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in ClipboardFormatClassifier.ValueFormats)
        {
            if (!formats.Contains(name)) continue;

            uint id = RegisterClipboardFormat(name);
            if (id == 0 || !IsClipboardFormatAvailable(id)) continue;

            IntPtr handle = GetClipboardData(id);
            if (handle == IntPtr.Zero) continue;

            IntPtr pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero) continue;

            try
            {
                if (GlobalSize(handle) >= (nuint)sizeof(int))
                    values[name] = Marshal.ReadInt32(pointer);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }

        return values;
    }

    /// <summary>Lê um formato nomeado (HTML é UTF-8; RTF é ASCII) com teto de tamanho.</summary>
    private static string? ReadFormatString(string formatName, bool utf8)
    {
        uint id = RegisterClipboardFormat(formatName);
        if (id == 0 || !IsClipboardFormatAvailable(id)) return null;

        IntPtr handle = GetClipboardData(id);
        if (handle == IntPtr.Zero) return null;

        IntPtr pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero) return null;

        try
        {
            UIntPtr size = GlobalSize(handle);
            if (size == 0 || size > (UIntPtr)(ClipboardProtocol.MaxInlineRichChars * 4)) return null;

            var buffer = new byte[(int)size];
            Marshal.Copy(pointer, buffer, 0, buffer.Length);

            int length = Array.IndexOf(buffer, (byte)0);
            if (length < 0) length = buffer.Length;

            string text = utf8 ? Encoding.UTF8.GetString(buffer, 0, length) : Encoding.ASCII.GetString(buffer, 0, length);
            return text.Length is > 0 and <= ClipboardProtocol.MaxInlineRichChars ? text : null;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static string? ReadText()
    {
        if (!IsClipboardFormatAvailable(CfUnicodeText)) return null;

        IntPtr handle = GetClipboardData(CfUnicodeText);
        if (handle == IntPtr.Zero) return null;

        // Lock antes do GlobalSize: bloco travado não é liberado sob nós entre o Get e o Size
        // (sondar um HGLOBAL liberado falha a validação de heap dentro do GlobalSize).
        IntPtr pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero) return null;

        try
        {
            ulong chars = GlobalSize(handle).ToUInt64() / sizeof(char);
            if (chars == 0) return null;
            int readable = (int)Math.Min(chars, MaxTextChars + 1UL);

            int length = 0;
            while (length < readable && Marshal.ReadInt16(pointer, length * sizeof(char)) != 0) length++;
            if (length == readable) throw new InvalidOperationException("texto do clipboard acima do limite ou sem terminador");
            return length == 0 ? null : Marshal.PtrToStringUni(pointer, length);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static string? GetFormatName(uint format)
    {
        var buffer = new StringBuilder(256);
        int length = GetClipboardFormatName(format, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private delegate IntPtr WndProcDelegate(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Hwnd;
        public uint Msg;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr newValue);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr window, int index, int newValue);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern int GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder name, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr handle);
}
