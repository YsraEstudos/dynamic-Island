using System.Runtime.InteropServices;

namespace SysGuard.Connect;

/// <summary>Retângulo em pixels físicos (o que o hook e <c>GetMonitorInfo</c> entregam).</summary>
internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public int ClampX(int x) => Math.Clamp(x, Left, Math.Max(Left, Right - 1));

    public int ClampY(int y) => Math.Clamp(y, Top, Math.Max(Top, Bottom - 1));

    /// <summary>Sobreposição vertical entre dois retângulos (para saber se dois monitores se encostam).</summary>
    public int OverlapY(PixelRect other) => Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top);

    public int OverlapX(PixelRect other) => Math.Min(Right, other.Right) - Math.Max(Left, other.Left);

    public override string ToString() => $"{Left},{Top} {Width}x{Height}";
}

/// <summary>Um monitor: limites em pixels físicos, área de trabalho, DPI e se é o primário.</summary>
internal sealed record DisplayInfo(string DeviceName, PixelRect Bounds, PixelRect WorkArea, bool IsPrimary, int Dpi)
{
    public string Describe() =>
        (IsPrimary ? "*" : " ") + DeviceName + " " + Bounds + " dpi=" + Dpi;
}

/// <summary>
/// Layout de monitores em coordenadas virtuais — podem ser negativas (monitor à esquerda do primário).
/// A enumeração usa <c>EnumDisplayMonitors</c>/<c>GetMonitorInfo</c>; <see cref="Create"/> é puro, para
/// o teste cobrir offsets, lacunas, monitores de alturas diferentes e DPI.
/// </summary>
internal sealed class DisplayLayout
{
    private readonly IReadOnlyList<DisplayInfo> _monitors;

    private DisplayLayout(IReadOnlyList<DisplayInfo> monitors)
    {
        _monitors = monitors;
        VirtualBounds = ComputeBounds(monitors);
    }

    public IReadOnlyList<DisplayInfo> Monitors => _monitors;

    /// <summary>Área virtual completa (pode começar em coordenada negativa).</summary>
    public PixelRect VirtualBounds { get; }

    public static DisplayLayout Create(IReadOnlyList<DisplayInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        return new DisplayLayout(monitors.Where(monitor => !monitor.Bounds.IsEmpty).ToList());
    }

    /// <summary>Lê os monitores reais. Nunca lança: em falha devolve layout vazio.</summary>
    public static DisplayLayout Enumerate()
    {
        var monitors = new List<DisplayInfo>(4);
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr hdc, ref NativeRect rect, IntPtr data) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(handle, ref info)) return true;

                int dpi = 96;
                try
                {
                    if (GetDpiForMonitor(handle, 0, out uint dpiX, out _) == 0 && dpiX > 0) dpi = (int)dpiX;
                }
                catch (DllNotFoundException)
                {
                    // Windows antigo sem shcore: fica 96.
                }

                var name = info.DeviceName;
                bool primary = (info.Flags & 1) != 0;
                monitors.Add(new DisplayInfo(
                    string.IsNullOrWhiteSpace(name) ? "monitor" + monitors.Count : name,
                    new PixelRect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom),
                    new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom),
                    primary,
                    dpi));

                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            ConnectLog.Warn("Connect: não foi possível enumerar monitores: " + ex.Message);
        }

        return Create(monitors);
    }

    public DisplayInfo? Containing(int x, int y)
    {
        foreach (var monitor in _monitors)
        {
            if (monitor.Bounds.Contains(x, y)) return monitor;
        }

        return null;
    }

    /// <summary>Monitor mais próximo de um ponto que está fora de todos (usado no retorno do controle).</summary>
    public DisplayInfo? Nearest(int x, int y)
    {
        DisplayInfo? best = null;
        long bestDistance = long.MaxValue;

        foreach (var monitor in _monitors)
        {
            int dx = x < monitor.Bounds.Left ? monitor.Bounds.Left - x
                : x >= monitor.Bounds.Right ? x - (monitor.Bounds.Right - 1) : 0;
            int dy = y < monitor.Bounds.Top ? monitor.Bounds.Top - y
                : y >= monitor.Bounds.Bottom ? y - (monitor.Bounds.Bottom - 1) : 0;

            long distance = ((long)dx * dx) + ((long)dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = monitor;
            }
        }

        return best;
    }

    /// <summary>
    /// True quando existe outro monitor encostado naquela borda. Um monitor sozinho naquela borda não
    /// pode disparar captura: o cursor não tem para onde ir.
    /// </summary>
    public bool HasNeighborOn(DisplayInfo monitor, ScreenEdge edge)
    {
        foreach (var other in _monitors)
        {
            if (ReferenceEquals(other, monitor)) continue;

            switch (edge)
            {
                case ScreenEdge.Right when other.Bounds.Left == monitor.Bounds.Right && monitor.Bounds.OverlapY(other.Bounds) > 0:
                case ScreenEdge.Left when other.Bounds.Right == monitor.Bounds.Left && monitor.Bounds.OverlapY(other.Bounds) > 0:
                case ScreenEdge.Top when other.Bounds.Bottom == monitor.Bounds.Top && monitor.Bounds.OverlapX(other.Bounds) > 0:
                case ScreenEdge.Bottom when other.Bounds.Top == monitor.Bounds.Bottom && monitor.Bounds.OverlapX(other.Bounds) > 0:
                    return true;
            }
        }

        return false;
    }

    /// <summary>Monitor vizinho da borda (o primeiro que encosta, para onde o controle vai).</summary>
    public DisplayInfo? NeighborOn(DisplayInfo monitor, ScreenEdge edge) =>
        _monitors.FirstOrDefault(other => !ReferenceEquals(other, monitor) && Touches(monitor, other, edge));

    private static bool Touches(DisplayInfo monitor, DisplayInfo other, ScreenEdge edge) => edge switch
    {
        ScreenEdge.Right => other.Bounds.Left == monitor.Bounds.Right && monitor.Bounds.OverlapY(other.Bounds) > 0,
        ScreenEdge.Left => other.Bounds.Right == monitor.Bounds.Left && monitor.Bounds.OverlapY(other.Bounds) > 0,
        ScreenEdge.Top => other.Bounds.Bottom == monitor.Bounds.Top && monitor.Bounds.OverlapX(other.Bounds) > 0,
        ScreenEdge.Bottom => other.Bounds.Top == monitor.Bounds.Bottom && monitor.Bounds.OverlapX(other.Bounds) > 0,
        _ => false,
    };

    private static PixelRect ComputeBounds(IReadOnlyList<DisplayInfo> monitors)
    {
        if (monitors.Count == 0) return new PixelRect(0, 0, 0, 0);

        int left = monitors.Min(monitor => monitor.Bounds.Left);
        int top = monitors.Min(monitor => monitor.Bounds.Top);
        int right = monitors.Max(monitor => monitor.Bounds.Right);
        int bottom = monitors.Max(monitor => monitor.Bounds.Bottom);
        return new PixelRect(left, top, right, bottom);
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref NativeRect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
