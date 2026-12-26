using System.Drawing;

namespace LanShelf.Windows;

internal static class DesktopLayout
{
    internal const double Margin = 8;
    internal static Rectangle Place(DesktopOptions options, Rectangle area, double dpi, bool expanded)
    {
        var (width, height) = options.Mode switch
        {
            ShelfMode.Tray => (options.TrayWidth, options.TrayHeight),
            ShelfMode.Left or ShelfMode.Right => expanded ? (360, 490) : (48, 130),
            ShelfMode.Top => expanded ? (500, 340) : (256, 36),
            _ => expanded ? (480, 328) : (212, 42)
        };
        var gap = Math.Max(1, (int)Math.Round(Margin * dpi));
        var horizontalGap = Math.Min(gap, Math.Max(0, (area.Width - 1) / 2));
        var verticalGap = Math.Min(gap, Math.Max(0, (area.Height - 1) / 2));
        width = Math.Min((int)Math.Round(width * dpi), Math.Max(1, area.Width - 2 * horizontalGap));
        height = Math.Min((int)Math.Round(height * dpi), Math.Max(1, area.Height - 2 * verticalGap));
        var freeX = Math.Max(0, area.Width - width - 2 * horizontalGap);
        var freeY = Math.Max(0, area.Height - height - 2 * verticalGap);
        var x = options.Mode switch
        {
            ShelfMode.Left => 0,
            ShelfMode.Right => freeX,
            ShelfMode.Tray => (int)Math.Round(freeX * options.TrayX),
            _ => freeX / 2
        };
        var y = options.Mode switch
        {
            ShelfMode.Left or ShelfMode.Right => freeY / 2,
            ShelfMode.Tray => (int)Math.Round(freeY * options.TrayY),
            _ => 0
        };
        return new Rectangle(area.Left + horizontalGap + x, area.Top + verticalGap + y, width, height);
    }

    internal static bool FillsDisplay(Rectangle window, Rectangle monitor, int tolerance = 2) =>
        window.Left <= monitor.Left + tolerance && window.Top <= monitor.Top + tolerance &&
        window.Right >= monitor.Right - tolerance && window.Bottom >= monitor.Bottom - tolerance;
}
