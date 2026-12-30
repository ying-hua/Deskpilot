using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace DeskPilot.Indicator;

internal static class PointerPainter
{
    private const int Side = 144;
    // The outermost point of the white outline, so clicks land where the arrow visibly points.
    private const float Tip = 62;

    internal static Point HotSpot(uint dpi) => new((int)(Tip * dpi / 96), (int)(Tip * dpi / 96));

    // A black arrow with a white outline in a soft blue glow, with straight (not premultiplied) alpha for a cursor.
    internal static Bitmap Draw(uint dpi)
    {
        var scale = dpi / 96f;
        var side = (int)Math.Round(Side * scale);
        var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        // Centred on the arrow's body rather than its tip.
        var centre = (Tip + 7) * scale;
        double spread = 22 * scale, edge = 68 * scale;
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                var distance = Math.Sqrt((x - centre) * (x - centre) + (y - centre) * (y - centre));
                var fade = Math.Clamp((edge - distance) / (20 * scale), 0, 1);
                var alpha = (int)Math.Round(92 * Math.Exp(-distance * distance / (2 * spread * spread)) * fade);
                image.SetPixel(x, y, alpha == 0 ? Color.Transparent : Color.FromArgb(alpha, BorderPainter.Glow));
            }

        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.ScaleTransform(scale, scale);
        graphics.TranslateTransform(Tip + 2.1f, Tip + 2.1f);
        using var arrow = new GraphicsPath();
        arrow.AddPolygon(new PointF[] { new(0, 0), new(13.6f, 4.2f), new(7.2f, 7.9f), new(4, 13.6f) });
        using var outline = new Pen(Color.White, 5.6f) { LineJoin = LineJoin.Round };
        using var body = new Pen(Color.Black, 1.8f) { LineJoin = LineJoin.Round };
        graphics.DrawPath(outline, arrow);
        graphics.DrawPath(body, arrow);
        graphics.FillPath(Brushes.Black, arrow);
        return image;
    }
}
