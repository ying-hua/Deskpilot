using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DeskPilot.Indicator;

// Shows our pointer in place of the system arrow, text, hand and busy cursors while control lasts. Windows draws it
// like any other cursor, so it never lags behind, covers a window or receives a click.
internal sealed class SystemCursor : IDisposable
{
    internal const string GuardArgument = "--restore-cursor";
    private const string Released = "released";
    // OCR_NORMAL, OCR_IBEAM, OCR_WAIT, OCR_HAND, OCR_APPSTARTING. Resize and "not allowed" cursors keep their meaning.
    private static readonly uint[] Replaced = [32512, 32513, 32514, 32649, 32650];
    private readonly Process guard;

    private SystemCursor(Process guard) => this.guard = guard;

    // Only decoration: control stays safe and visible without it, so a failure leaves the ordinary cursor.
    internal static SystemCursor? TryShow(uint dpi)
    {
        SystemCursor? cursor = null;
        try
        {
            cursor = new SystemCursor(StartGuard());
            using var image = PointerPainter.Draw(dpi);
            foreach (var id in Replaced)
            {
                var handle = Create(image, PointerPainter.HotSpot(dpi));
                // Windows owns and destroys the handle after success.
                if (SetSystemCursor(handle, id)) continue;
                var error = Marshal.GetLastPInvokeError();
                DestroyCursor(handle);
                throw new Win32Exception(error);
            }
            return cursor;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or IOException or ArgumentException)
        {
            cursor?.Dispose();
            return null;
        }
    }

    // The replacement is global and outlives its process. A second process therefore holds the other end of a pipe,
    // which Windows closes however this one ends, and then puts the user's cursors back.
    private static Process StartGuard()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        return Process.Start(new ProcessStartInfo(path, GuardArgument)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Cannot start the cursor guard.");
    }

    internal static int RunGuard()
    {
        if (!Console.IsInputRedirected) return 2;
        using var reader = new StreamReader(Console.OpenStandardInput());
        // A normal end has already restored the cursors. Doing it again could undo the next session's pointer.
        if (reader.ReadLine() != Released) Restore();
        return 0;
    }

    // Reloads the user's own cursor scheme.
    private static void Restore() => SystemParametersInfoW(0x57, 0, 0, 0);

    private static nint Create(Bitmap image, Point hotSpot)
    {
        nint color = 0, mask = 0;
        try
        {
            // A cursor takes straight alpha. GetHbitmap would premultiply, and the glow would turn grey.
            var pixels = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            color = CreateBitmap(image.Width, image.Height, 1, 32, pixels.Scan0);
            image.UnlockBits(pixels);
            mask = CreateBitmap(image.Width, image.Height, 1, 1, 0);
            var info = new IconInfo { HotX = hotSpot.X, HotY = hotSpot.Y, Mask = mask, Color = color };
            var cursor = color == 0 || mask == 0 ? 0 : CreateIconIndirect(in info);
            return cursor != 0 ? cursor : throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (color != 0) DeleteObject(color);
            if (mask != 0) DeleteObject(mask);
        }
    }

    public void Dispose()
    {
        Restore();
        try
        {
            guard.StandardInput.WriteLine(Released);
            guard.StandardInput.Close();
        }
        catch (IOException)
        {
            // The guard is already gone, and the cursors are back.
        }
        guard.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon, HotX, HotY;
        public nint Mask, Color;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconIndirect(in IconInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetSystemCursor(nint cursor, uint id);

    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(nint cursor);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, nint value, uint flags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, nint data);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint value);
}
