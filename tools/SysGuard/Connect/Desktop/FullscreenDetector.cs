using System.Runtime.InteropServices;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Janela em primeiro plano: retângulo, classe e se é uma janela normal de aplicativo.</summary>
internal readonly record struct ForegroundWindow(int Left, int Top, int Right, int Bottom, string ClassName, bool Visible,
    bool IsMaximizedWithCaption = false)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;
}

/// <summary>Lê a janela em primeiro plano. Separado do detector para o teste não depender do desktop.</summary>
internal interface IForegroundWindowSource
{
    ForegroundWindow? Current();
}

/// <summary>Implementação Win32: <c>GetForegroundWindow</c> + <c>GetWindowRect</c> + classe.</summary>
internal sealed class Win32ForegroundWindowSource : IForegroundWindowSource
{
    private const int GwlStyle = -16;
    private const int WsCaption = 0x00C00000;
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",          // desktop
        "WorkerW",          // desktop (papel de parede)
        "Shell_TrayWnd",    // barra de tarefas
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",   // superfícies do sistema
        "ApplicationFrameWindow",       // host de apps UWP (pode ser tela cheia legítima; tratado pelo retângulo)
    };

    public ForegroundWindow? Current()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero) return null;

        if (!GetWindowRect(window, out var rect)) return null;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;

        var buffer = new StringBuilder(256);
        int length = GetClassName(window, buffer, buffer.Capacity);
        string className = length > 0 ? buffer.ToString(0, length) : string.Empty;

        bool visible = IsWindowVisible(window);
        bool maximizedWithCaption = IsZoomed(window) && (GetWindowStyle(window, GwlStyle) & WsCaption) == WsCaption;
        return new ForegroundWindow(rect.Left, rect.Top, rect.Right, rect.Bottom, className, visible, maximizedWithCaption);
    }

    public static bool IsShellClass(string className) => ShellClasses.Contains(className);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowStyle(IntPtr window, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);
}

/// <summary>
/// Decide se a janela em primeiro plano está em tela cheia "de verdade" — cobrindo um monitor inteiro,
/// visível e sem ser a área de trabalho/barra de tarefas. É a regra da pausa em jogos (§5.1).
/// </summary>
internal static class FullscreenDetector
{
    public const int DefaultTolerancePx = 2;

    public static bool IsFullscreen(
        ForegroundWindow? window,
        DisplayLayout layout,
        int tolerancePx = DefaultTolerancePx)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (window is not { Visible: true, IsMaximizedWithCaption: false } candidate) return false;
        if (candidate.Width <= 0 || candidate.Height <= 0) return false;
        if (Win32ForegroundWindowSource.IsShellClass(candidate.ClassName)) return false;

        int tolerance = Math.Max(0, tolerancePx);

        foreach (var monitor in layout.Monitors)
        {
            var bounds = monitor.Bounds;
            if (Math.Abs(candidate.Left - bounds.Left) > tolerance) continue;
            if (Math.Abs(candidate.Top - bounds.Top) > tolerance) continue;
            if (Math.Abs(candidate.Right - bounds.Right) > tolerance) continue;
            if (Math.Abs(candidate.Bottom - bounds.Bottom) > tolerance) continue;

            return true;
        }

        return false;
    }
}
