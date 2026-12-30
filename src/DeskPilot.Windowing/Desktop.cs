namespace DeskPilot.Windowing;

/// <summary>Physical DWM bounds for a top-level window. Minimized bounds are not usable for input.</summary>
public sealed record WindowInfo(long Id, int Pid, long StartedUtcTicks, string App, string Title,
    int X, int Y, int Width, int Height, bool Minimized);

/// <summary>PNG pixel (x, y) maps to physical screen pixel (X + x, Y + y), including on secondary monitors.</summary>
public sealed record Frame(byte[] Png, int Width, int Height, int X, int Y)
{
    /// <summary>A short digest of every tile, row by row, so that one part of two pictures can be compared.</summary>
    public byte[] Tiles { get; init; } = [];
}

public static class FrameTiles
{
    public const int Size = 16, DigestBytes = 4;

    public static byte[] Of(ReadOnlySpan<byte> bgra, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(bgra.Length, checked(width * height * 4));
        var tiles = new byte[(width + Size - 1) / Size * ((height + Size - 1) / Size) * DigestBytes];
        var at = 0;
        Span<byte> pixels = stackalloc byte[Size * Size * 4], digest = stackalloc byte[32];
        for (var top = 0; top < height; top += Size)
            for (var left = 0; left < width; left += Size, at += DigestBytes)
            {
                var bytes = Math.Min(Size, width - left) * 4;
                var rows = Math.Min(Size, height - top);
                for (var y = 0; y < rows; y++)
                    bgra.Slice(((top + y) * width + left) * 4, bytes).CopyTo(pixels[(y * bytes)..]);
                System.Security.Cryptography.SHA256.HashData(pixels[..(rows * bytes)], digest);
                digest[..DigestBytes].CopyTo(tiles.AsSpan(at));
            }
        return tiles;
    }
}

public sealed record OcrLine(string Text, int X, int Y, int Width, int Height);

public sealed record OcrPage(string Language, IReadOnlyList<OcrLine> Lines, bool Truncated);

public static class Desktop
{
    public static void EnableDpiAwareness() => WindowCatalog.EnableDpiAwareness();

    public static IReadOnlyList<WindowInfo> ListWindows() => WindowCatalog.Enumerate();

    public static WindowInfo GetWindow(long id) => WindowCatalog.Read(id).Info;

    public static Task<WindowInfo> RestoreAsync(WindowInfo expected, CancellationToken cancellationToken) =>
        RunBoundedAsync("Window restore", 3, cancellationToken, token => WindowRestore.RunAsync(expected, token));

    public static Task<OcrPage> ReadTextAsync(Frame frame, CancellationToken cancellationToken) =>
        RunBoundedAsync("Local OCR", 10, cancellationToken, token => FrameOcr.RunAsync(frame, token));

    public static Task<Frame> CaptureAsync(WindowInfo expected, CancellationToken cancellationToken) =>
        RunBoundedAsync("Window capture", 5, cancellationToken, token => WindowCapture.RunAsync(expected, token));

    private static async Task<T> RunBoundedAsync<T>(string operation, int seconds, CancellationToken cancellationToken,
        Func<CancellationToken, Task<T>> run)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        try
        {
            // Native setup and window queries may themselves block the caller's UI thread.
            return await Task.Run(() => run(token), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{operation} timed out after {seconds} seconds.", ex);
        }
    }
}
