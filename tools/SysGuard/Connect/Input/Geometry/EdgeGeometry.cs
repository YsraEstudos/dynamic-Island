namespace SysGuard.Connect;

/// <summary>Borda da tela onde o cursor sai (e para onde o controle vai).</summary>
internal enum ScreenEdge
{
    None = 0,
    Left,
    Right,
    Top,
    Bottom,
}

/// <summary>
/// Travessia de borda: qual borda e em que fração (0..1) ao longo dela. A fração usa só o trecho que
/// de fato encosta no monitor vizinho, para o cursor não nascer fora da tela do outro lado.
/// </summary>
internal readonly record struct EdgeCrossing(ScreenEdge Edge, double Fraction)
{
    public bool IsValid => Edge != ScreenEdge.None;
}

/// <summary>
/// Geometria da troca de tela. Puro e independente do hook: o teste cobre bordas, cantos, monitores de
/// alturas diferentes, offsets negativos e o mapeamento de volta.
/// </summary>
internal static class EdgeGeometry
{
    /// <summary>Margem nas pontas: evita prender o cursor no canto entre dois monitores.</summary>
    public const double CornerMargin = 0.04;

    /// <summary>
    /// Detecta se o ponto está dentro da faixa de captura de alguma borda do monitor. Precisa haver
    /// vizinho naquela borda (senão o cursor simplesmente bate no limite da área virtual).
    /// </summary>
    public static bool TryDetectCrossing(DisplayLayout layout, DisplayInfo monitor, int x, int y, int insetPx, out EdgeCrossing crossing)
    {
        crossing = default;
        if (insetPx < 0) insetPx = 0;
        if (!monitor.Bounds.Contains(x, y)) return false;

        int left = x - monitor.Bounds.Left;
        int right = monitor.Bounds.Right - 1 - x;
        int top = y - monitor.Bounds.Top;
        int bottom = monitor.Bounds.Bottom - 1 - y;

        // A borda mais próxima vence; empate segue a ordem esquerda/direita/cima/baixo.
        var edge = ScreenEdge.None;
        int best = int.MaxValue;

        if (left <= insetPx && left <= best && layout.HasNeighborOn(monitor, ScreenEdge.Left)) { edge = ScreenEdge.Left; best = left; }
        if (right <= insetPx && right < best && layout.HasNeighborOn(monitor, ScreenEdge.Right)) { edge = ScreenEdge.Right; best = right; }
        if (top <= insetPx && top < best && layout.HasNeighborOn(monitor, ScreenEdge.Top)) { edge = ScreenEdge.Top; best = top; }
        if (bottom <= insetPx && bottom < best && layout.HasNeighborOn(monitor, ScreenEdge.Bottom)) { edge = ScreenEdge.Bottom; best = bottom; }

        if (edge == ScreenEdge.None) return false;

        var neighbor = layout.NeighborOn(monitor, edge);
        if (neighbor is null) return false;

        crossing = new EdgeCrossing(edge, ComputeFraction(monitor, neighbor, edge, x, y));
        return true;
    }

    public static bool TryDetectExternalCrossing(DisplayLayout layout, DisplayInfo monitor, ScreenEdge edge,
        int x, int y, int insetPx, out EdgeCrossing crossing)
    {
        crossing = default;
        var bounds = monitor.Bounds;
        var desktop = layout.VirtualBounds;
        if (!bounds.Contains(x, y) || layout.HasNeighborOn(monitor, edge)) return false;

        int distance = edge switch
        {
            ScreenEdge.Left when bounds.Left == desktop.Left => x - bounds.Left,
            ScreenEdge.Right when bounds.Right == desktop.Right => bounds.Right - 1 - x,
            ScreenEdge.Top when bounds.Top == desktop.Top => y - bounds.Top,
            ScreenEdge.Bottom when bounds.Bottom == desktop.Bottom => bounds.Bottom - 1 - y,
            _ => int.MaxValue,
        };
        if (distance > insetPx) return false;

        var (relativeX, relativeY) = ToRelative(monitor, x, y);
        double fraction = edge is ScreenEdge.Left or ScreenEdge.Right ? relativeY : relativeX;
        crossing = new EdgeCrossing(edge, Math.Clamp(fraction, CornerMargin, 1 - CornerMargin));
        return true;
    }

    /// <summary>
    /// Fração ao longo da borda, medida só no trecho compartilhado com o vizinho e limitada pela
    /// margem dos cantos. Sem sobreposição (monitores desalinhados), usa o centro do vizinho.
    /// </summary>
    public static double ComputeFraction(DisplayInfo monitor, DisplayInfo neighbor, ScreenEdge edge, int x, int y)
    {
        if (edge is ScreenEdge.Left or ScreenEdge.Right)
        {
            int from = Math.Max(monitor.Bounds.Top, neighbor.Bounds.Top);
            int to = Math.Min(monitor.Bounds.Bottom, neighbor.Bounds.Bottom);
            int span = to - from;
            if (span <= 0) return 0.5;

            double fraction = (y - from) / (double)span;
            return Math.Clamp(fraction, CornerMargin, 1 - CornerMargin);
        }

        int start = Math.Max(monitor.Bounds.Left, neighbor.Bounds.Left);
        int end = Math.Min(monitor.Bounds.Right, neighbor.Bounds.Right);
        int width = end - start;
        if (width <= 0) return 0.5;

        double along = (x - start) / (double)width;
        return Math.Clamp(along, CornerMargin, 1 - CornerMargin);
    }

    /// <summary>
    /// Posição absoluta no monitor de destino ao entrar por ele. Sai pela direita de A, entra pela
    /// esquerda de B (e assim por diante), com alguns pixels para dentro.
    /// </summary>
    public static (int X, int Y) MapToTarget(DisplayInfo target, ScreenEdge sourceEdge, double fraction, int insetPx = 2)
    {
        ArgumentNullException.ThrowIfNull(target);

        double clamped = Math.Clamp(fraction, 0d, 1d);
        var bounds = target.Bounds;
        int inset = Math.Max(0, insetPx);

        return sourceEdge switch
        {
            ScreenEdge.Right => (bounds.Left + inset, ClampY(bounds, clamped)),
            ScreenEdge.Left => (bounds.Right - 1 - inset, ClampY(bounds, clamped)),
            ScreenEdge.Bottom => (ClampX(bounds, clamped), bounds.Top + inset),
            ScreenEdge.Top => (ClampX(bounds, clamped), bounds.Bottom - 1 - inset),
            _ => (bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
        };
    }

    /// <summary>Fração (0..1) da posição absoluta dentro do monitor — o que o destino recebe.</summary>
    public static (double X, double Y) ToRelative(DisplayInfo monitor, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(monitor);

        var bounds = monitor.Bounds;
        double relativeX = bounds.Width <= 1 ? 0 : (x - bounds.Left) / (double)(bounds.Width - 1);
        double relativeY = bounds.Height <= 1 ? 0 : (y - bounds.Top) / (double)(bounds.Height - 1);
        return (Math.Clamp(relativeX, 0, 1), Math.Clamp(relativeY, 0, 1));
    }

    private static int ClampY(PixelRect bounds, double fraction) =>
        bounds.ClampY(bounds.Top + (int)Math.Round(fraction * (bounds.Height - 1)));

    private static int ClampX(PixelRect bounds, double fraction) =>
        bounds.ClampX(bounds.Left + (int)Math.Round(fraction * (bounds.Width - 1)));
}
