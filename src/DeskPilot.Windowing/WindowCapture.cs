using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskPilot.Windowing;

internal static class WindowCapture
{
    internal static async Task<Frame> RunAsync(WindowInfo expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Minimized)
            throw new InvalidOperationException("Cannot capture a minimized window.");

        var initial = Verify(expected);
        if (!GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows Graphics Capture is unavailable in this session.");

        token.ThrowIfCancellationRequested();
        var item = CaptureInterop.CreateItem((nint)expected.Id);
        var size = item.Size;
        var origin = Origin(initial, size.Width, size.Height);
        using var device = CaptureInterop.CreateDevice();
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;

        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = false;
        void OnClosed(GraphicsCaptureItem sender, object args)
        {
            Volatile.Write(ref closed, true);
            signal.TrySetResult(false);
        }
        void OnFrame(Direct3D11CaptureFramePool sender, object args) => signal.TrySetResult(true);

        item.Closed += OnClosed;
        try
        {
            pool.FrameArrived += OnFrame;
            Verify(expected, initial);
            token.ThrowIfCancellationRequested();
            session.StartCapture();
            if (!await signal.Task.WaitAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("The target window closed before a frame arrived.");

            using var frame = pool.TryGetNextFrame()
                ?? throw new InvalidOperationException("Windows Graphics Capture returned no frame.");
            var content = frame.ContentSize;
            if (content.Width != size.Width || content.Height != size.Height)
                throw new InvalidOperationException("The window changed size during capture.");
            using var surface = frame.Surface;
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface, BitmapAlphaMode.Premultiplied)
                .AsTask(token).ConfigureAwait(false);
            if (bitmap.PixelWidth != content.Width || bitmap.PixelHeight != content.Height)
                throw new InvalidOperationException("The capture surface does not match the window content size.");

            var png = await EncodeAsync(bitmap, token).ConfigureAwait(false);
            Verify(expected, initial);
            if (Volatile.Read(ref closed))
                throw new InvalidOperationException("The target window closed during capture.");
            token.ThrowIfCancellationRequested();
            var pixels = new byte[checked(content.Width * content.Height * 4)];
            bitmap.CopyToBuffer(pixels.AsBuffer());
            return new Frame(png, content.Width, content.Height, origin.X, origin.Y)
            {
                Tiles = FrameTiles.Of(pixels, content.Width, content.Height)
            };
        }
        finally
        {
            pool.FrameArrived -= OnFrame;
            item.Closed -= OnClosed;
        }
    }

    private static WindowSnapshot Verify(WindowInfo expected, WindowSnapshot? initial = null)
    {
        var snapshot = WindowCatalog.ReadTarget(expected, initial?.ThreadId, requireAffinity: false);
        if (snapshot.Info.Minimized || !snapshot.MatchesBounds(expected)
            || (initial != null && snapshot.Outer != initial.Outer))
            throw new InvalidOperationException("The window was minimized, moved or resized. Refresh the window details.");
        return snapshot;
    }

    internal static (int X, int Y) Origin(WindowSnapshot snapshot, int width, int height)
    {
        // GetWindowRect may include invisible resize borders. Do not estimate their size or scale.
        var visible = snapshot.Info;
        var outer = snapshot.Outer;
        var matchesVisible = visible.Width == width && visible.Height == height;
        var matchesOuter = outer.Width == width && outer.Height == height;
        if (width <= 0 || height <= 0 || (!matchesVisible && !matchesOuter)
            || (matchesVisible && matchesOuter && (visible.X != outer.Left || visible.Y != outer.Top)))
            throw new InvalidOperationException("Cannot map the captured pixels to verified physical window bounds.");
        if (matchesOuter)
            return (outer.Left, outer.Top);
        return (visible.X, visible.Y);
    }

    private static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream)
            .AsTask(token).ConfigureAwait(false);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
        var length = checked((int)stream.Size);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        if (length == 0 || await reader.LoadAsync((uint)length).AsTask(token).ConfigureAwait(false) != length)
            throw new InvalidDataException("Windows returned an incomplete PNG.");
        var bytes = new byte[length];
        reader.ReadBytes(bytes);
        return bytes;
    }
}
