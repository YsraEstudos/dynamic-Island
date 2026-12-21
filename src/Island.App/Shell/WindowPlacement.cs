using System.Windows;
using System.Windows.Interop;
using Island.Windows.Display;
using Point = System.Windows.Point;

namespace Island.App.Shell;

/// <summary>Screen-space helpers (DIPs) for windows that grow out of a widget.</summary>
public static class WindowPlacement
{
    /// <summary>The element's bounds on screen in DIPs, or null when it is not currently shown.</summary>
    public static Rect? ScreenBounds(FrameworkElement element)
    {
        if (!element.IsLoaded || !element.IsVisible || element.ActualWidth < 1 || element.ActualHeight < 1) return null;
        if (PresentationSource.FromVisual(element) is not { CompositionTarget: { } target }) return null;

        var toDips = target.TransformFromDevice;
        Point topLeft = toDips.Transform(element.PointToScreen(new Point(0, 0)));
        Point bottomRight = toDips.Transform(element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight)));
        return new Rect(topLeft, bottomRight);
    }

    /// <summary>
    /// Work area (DIPs) of the monitor that holds <paramref name="element"/> (its window handle, or its on-screen
    /// position when the element is shown). Falls back to <see cref="WorkArea"/> (primary) when the monitor cannot be resolved.
    /// </summary>
    public static Rect WorkAreaFor(FrameworkElement element)
    {
        if (element is null) return SystemParameters.WorkArea;
        try
        {
            bool found = false;
            MonitorService.WorkAreaPixels area = default;

            Window? window = element as Window ?? Window.GetWindow(element);
            if (window is not null)
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero) found = MonitorService.TryWorkAreaForWindow(hwnd, out area);
            }

            if (!found && element.IsLoaded && PresentationSource.FromVisual(element) is not null)
            {
                Point screen = element.PointToScreen(new Point(0, 0));
                found = MonitorService.TryWorkAreaForPoint((int)Math.Round(screen.X), (int)Math.Round(screen.Y), out area);
            }

            if (!found) return SystemParameters.WorkArea;

            double scale = area.DpiScale > 0 ? area.DpiScale : WindowScale(element);
            if (scale <= 0) scale = 1.0;
            Rect rect = new(area.X / scale, area.Y / scale, area.Width / scale, area.Height / scale);
            return rect.Width > 0 && rect.Height > 0 ? rect : SystemParameters.WorkArea;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return SystemParameters.WorkArea;
        }
    }

    private static double WindowScale(FrameworkElement element)
    {
        if (PresentationSource.FromVisual(element) is { CompositionTarget: { } target } && target.TransformFromDevice.M11 > 0)
            return 1.0 / target.TransformFromDevice.M11;
        return 1.0;
    }

    /// <summary>Keeps <paramref name="rect"/> inside <paramref name="area"/>, shrinking it only when it cannot fit.</summary>
    public static Rect Clamp(Rect rect, Rect area)
    {
        double width = Math.Min(rect.Width, area.Width);
        double height = Math.Min(rect.Height, area.Height);
        double x = Math.Min(Math.Max(rect.X, area.Left), area.Right - width);
        double y = Math.Min(Math.Max(rect.Y, area.Top), area.Bottom - height);
        return new Rect(x, y, width, height);
    }

    /// <summary>Primary monitor work area; kept as the fallback when no element/monitor can be resolved.</summary>
    public static Rect WorkArea => SystemParameters.WorkArea;
}
