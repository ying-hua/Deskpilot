using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace DeskPilot.Indicator;

internal sealed class BorderPainter
{
    internal static readonly Color Glow = Color.FromArgb(0, 134, 255);
    private const string Notice = "Deskpilot is using your computer", Hint = "Esc to cancel";
    private const int BadgeTop = 12, BadgeHeight = 34, BadgeWidth = 336;
    private const double Peak = 168;
    // Ordered dithering. A wide, faint gradient would otherwise show visible steps.
    private static readonly byte[] Bayer = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    private readonly Size size;
    private readonly float scale;
    private readonly int glow;
    private readonly bool badge;

    internal BorderPainter(Size size, uint dpi, bool primary)
    {
        if (dpi is < 48 or > 768 || size.Width < 120 || size.Height < 120)
            throw new ArgumentOutOfRangeException(nameof(size), "Unsupported monitor geometry.");
        this.size = size;
        scale = dpi / 96f;
        glow = Math.Min(Pixels(72), Math.Min(size.Width, size.Height) / 4);
        badge = primary && size.Width >= Pixels(BadgeWidth + 40) && size.Height >= Pixels(160);
    }

    private int Pixels(int value) => Math.Max(1, (int)Math.Round(value * scale));

    // Four non-overlapping surfaces keep the entire monitor interior free of a layered window.
    internal IEnumerable<Rectangle> Strips()
    {
        var top = badge ? Math.Max(glow, Pixels(BadgeTop + BadgeHeight + 14)) : glow;
        yield return new Rectangle(0, 0, size.Width, top);
        yield return new Rectangle(0, size.Height - glow, size.Width, glow);
        yield return new Rectangle(0, top, glow, size.Height - top - glow);
        yield return new Rectangle(size.Width - glow, top, glow, size.Height - top - glow);
    }

    internal void Paint(Graphics graphics, Rectangle strip)
    {
        PaintGlow(graphics, strip);
        if (badge && strip.Top == 0) PaintBadge(graphics);
    }

    private double Strength(int position, int length)
    {
        var distance = Math.Min(position, length - 1 - position);
        return distance >= glow ? 0 : Math.Pow(1 - (double)distance / glow, 2.2);
    }

    private void PaintGlow(Graphics graphics, Rectangle strip)
    {
        var across = Enumerable.Range(strip.X, strip.Width).Select(x => Strength(x, size.Width)).ToArray();
        var pixels = new int[strip.Width * strip.Height];
        for (var y = 0; y < strip.Height; y++)
        {
            var down = Strength(strip.Y + y, size.Height);
            for (var x = 0; x < strip.Width; x++)
            {
                // Joining both directions this way rounds the corners instead of leaving a diagonal crease.
                var strength = 1 - (1 - across[x]) * (1 - down);
                var alpha = (int)(Peak * strength + (Bayer[(y & 3) * 4 + (x & 3)] + 0.5) / 16);
                pixels[y * strip.Width + x] =
                    alpha << 24 | Glow.R * alpha / 255 << 16 | Glow.G * alpha / 255 << 8 | Glow.B * alpha / 255;
            }
        }
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var image = new Bitmap(strip.Width, strip.Height, strip.Width * 4, PixelFormat.Format32bppPArgb,
                pinned.AddrOfPinnedObject());
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImage(image, new Rectangle(Point.Empty, strip.Size), new Rectangle(Point.Empty, strip.Size), GraphicsUnit.Pixel);
            graphics.CompositingMode = CompositingMode.SourceOver;
        }
        finally
        {
            pinned.Free();
        }
    }

    private void PaintBadge(Graphics graphics)
    {
        graphics.ResetTransform();
        graphics.ScaleTransform(scale, scale);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var area = new RectangleF((size.Width / scale - BadgeWidth) / 2, BadgeTop, BadgeWidth, BadgeHeight);
        for (var i = 10; i > 0; i--)
        {
            using var shadow = new SolidBrush(Color.FromArgb(5, 0, 12, 40));
            using var spread = Pill(RectangleF.Inflate(new RectangleF(area.X, area.Y + 2, area.Width, area.Height), i, i));
            graphics.FillPath(shadow, spread);
        }
        using var shape = Pill(area);
        using var background = new SolidBrush(Color.FromArgb(240, 18, 20, 26));
        using var outline = new Pen(Color.FromArgb(46, 255, 255, 255));
        using var hint = new SolidBrush(Color.FromArgb(166, 176, 190));
        using var bold = new Font("Segoe UI Semibold", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var plain = new Font("Segoe UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        using var left = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var right = new StringFormat(left) { Alignment = StringAlignment.Far };
        graphics.FillPath(background, shape);
        graphics.DrawPath(outline, shape);
        var text = RectangleF.Inflate(area, -15, 0);
        graphics.DrawString(Notice, bold, Brushes.White, text, left);
        graphics.DrawString(Hint, plain, hint, text, right);
    }

    private static GraphicsPath Pill(RectangleF area)
    {
        var path = new GraphicsPath();
        path.AddArc(area.X, area.Y, area.Height, area.Height, 90, 180);
        path.AddArc(area.Right - area.Height, area.Y, area.Height, area.Height, -90, 180);
        path.CloseFigure();
        return path;
    }
}
