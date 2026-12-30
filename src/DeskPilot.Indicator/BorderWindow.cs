using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DeskPilot.Indicator;

internal sealed class BorderWindow : NativeWindow, IDisposable
{
    internal const int HotkeyId = 1;
    internal const int HotkeyMessage = 0x0312;
    private const int Topmost = 0x8, Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000;
    private const int Styles = Topmost | Transparent | ToolWindow | Layered | NoActivate;
    private readonly IndicatorLifetime lifetime;
    private readonly Rectangle bounds;

    internal BorderWindow(IndicatorLifetime lifetime, Rectangle bounds)
    {
        this.lifetime = lifetime;
        this.bounds = bounds;
        CreateHandle(new CreateParams
        {
            Caption = string.Empty,
            Style = unchecked((int)0x80000000), // WS_POPUP
            ExStyle = Styles,
            X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height
        });
    }

    internal bool VisibleAndIntact() => Handle != 0 && !IsIconic(Handle) && SessionGuard.Visible(Handle)
        && (GetWindowLongPtrW(Handle, -20) & Styles) == Styles
        && GetWindowRect(Handle, out var rect)
        && Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) == bounds;

    internal void Show()
    {
        const uint noActivateShow = 0x10 | 0x40;
        if (!SetWindowPos(Handle, -1, bounds.X, bounds.Y, bounds.Width, bounds.Height, noActivateShow))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal void Paint(BorderPainter painter, Rectangle strip)
    {
        // Draw only into a private top-down, premultiplied 32-bit DIB. No display DC is acquired.
        var dc = CreateCompatibleDC(0);
        if (dc == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        nint bitmap = 0, previous = 0;
        try
        {
            var header = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = strip.Width, Height = -strip.Height,
                Planes = 1, BitCount = 32
            };
            bitmap = CreateDIBSection(dc, in header, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            using (var image = new Bitmap(strip.Width, strip.Height, strip.Width * 4, PixelFormat.Format32bppPArgb, pixels))
            using (var graphics = Graphics.FromImage(image))
                painter.Paint(graphics, strip);

            previous = SelectObject(dc, bitmap);
            if (previous == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var blend = new Blend { Alpha = 255, Format = 1 };
            if (!UpdateLayeredWindow(Handle, 0, bounds.Location, strip.Size, dc, Point.Empty, 0, in blend, 2))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case 0x0084: // WM_NCHITTEST
                message.Result = -1; // HTTRANSPARENT
                return;
            case 0x0021: // WM_MOUSEACTIVATE
                message.Result = 3; // MA_NOACTIVATE
                return;
            case HotkeyMessage when message.WParam == HotkeyId:
            case 0x0010: // WM_CLOSE
                lifetime.Revoke();
                return;
            case 0x0002: // WM_DESTROY
            case 0x0011: // WM_QUERYENDSESSION
            case 0x0016: // WM_ENDSESSION
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x02E0: // WM_DPICHANGED
            case 0x02B1: // WM_WTSSESSION_CHANGE
            case 0x0218 when message.WParam == 4: // PBT_APMSUSPEND
                lifetime.Revoke();
                break;
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (Handle != 0) DestroyHandle();
        GC.SuppressFinalize(this);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int HorizontalResolution, VerticalResolution;
        public uint Colors, ImportantColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend
    {
        public byte Operation, Flags, Alpha, Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint window, nint destination, in Point location, in Size size,
        nint source, in Point origin, uint key, in Blend blend, uint flags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, in BitmapHeader header, uint usage, out nint bits,
        nint section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint dc, nint value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
}
