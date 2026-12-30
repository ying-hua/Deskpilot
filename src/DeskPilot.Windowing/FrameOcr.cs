using Windows.Foundation;
using Windows.Graphics.Imaging;
using OcrEngine = Windows.Media.Ocr.OcrEngine;

namespace DeskPilot.Windowing;

internal static class FrameOcr
{
    private const int MaxPngBytes = 64 * 1024 * 1024;
    private const int MaxPixels = 32 * 1024 * 1024;
    private const int MaxLines = 256;
    private const int MaxCharacters = 32768;

    internal static async Task<OcrPage> RunAsync(Frame frame, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Png is not { Length: > 0 and <= MaxPngBytes }
            || frame.Width is <= 0 or > 16384 || frame.Height is <= 0 or > 16384
            || (long)frame.Width * frame.Height > MaxPixels)
            throw new InvalidDataException("The PNG frame is empty or exceeds the local OCR size limits.");

        using var source = new MemoryStream(frame.Png, writable: false);
        using var stream = source.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream)
            .AsTask(token).ConfigureAwait(false);
        if (decoder.FrameCount != 1 || decoder.PixelWidth != frame.Width || decoder.PixelHeight != frame.Height)
            throw new InvalidDataException("Expected one PNG image matching the frame dimensions.");

        token.ThrowIfCancellationRequested();
        var engine = CreateEngine();
        var edgeLimit = Math.Min(4096u, OcrEngine.MaxImageDimension);
        var scale = Math.Min(1d, (double)edgeLimit / Math.Max(frame.Width, frame.Height));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(frame.Width * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(frame.Height * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
            .AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);

        // Use each decoded dimension: rounding a downscaled height can change its ratio.
        var scaleX = (double)frame.Width / bitmap.PixelWidth;
        var scaleY = (double)frame.Height / bitmap.PixelHeight;
        // OCR reports word rectangles in a deskewed image, not directly over the input pixels.
        var (sin, cos) = Math.SinCos((result.TextAngle ?? 0) * Math.PI / 180);
        var centerX = bitmap.PixelWidth / 2d;
        var centerY = bitmap.PixelHeight / 2d;
        Point Map(double x, double y)
        {
            x -= centerX;
            y -= centerY;
            return new Point((centerX + x * cos - y * sin) * scaleX, (centerY + x * sin + y * cos) * scaleY);
        }

        var language = engine.RecognizerLanguage.LanguageTag;
        var lines = new List<OcrLine>();
        var remaining = MaxCharacters;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            var text = line.Text;
            if (lines.Count == MaxLines || text.Length > remaining)
                return new OcrPage(language, lines, Truncated: true);

            var bounds = Windows.Foundation.Rect.Empty;
            foreach (var word in line.Words)
            {
                var box = word.BoundingRect;
                bounds.Union(Map(box.Left, box.Top));
                bounds.Union(Map(box.Left, box.Bottom));
                bounds.Union(Map(box.Right, box.Top));
                bounds.Union(Map(box.Right, box.Bottom));
            }
            var x = Math.Clamp((int)Math.Floor(bounds.Left), 0, frame.Width);
            var y = Math.Clamp((int)Math.Floor(bounds.Top), 0, frame.Height);
            var right = Math.Clamp((int)Math.Ceiling(bounds.Right), 0, frame.Width);
            var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), 0, frame.Height);
            if (right <= x || bottom <= y)
                throw new InvalidDataException("Windows OCR returned invalid line bounds.");
            lines.Add(new OcrLine(text, x, y, right - x, bottom - y));
            remaining -= text.Length;
        }
        return new OcrPage(language, lines, Truncated: false);
    }

    private static OcrEngine CreateEngine()
    {
        // The Chinese recognizer also handles Latin text in the same image.
        var languages = OcrEngine.AvailableRecognizerLanguages.OrderBy(language => language.LanguageTag switch
        {
            "zh-Hans-CN" or "zh-Hans" or "zh-CN" => 0,
            var tag when tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) => 1,
            var tag when tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase) => 2,
            _ => 3
        });
        foreach (var language in languages)
            if (OcrEngine.TryCreateFromLanguage(language) is { } engine)
                return engine;
        throw new PlatformNotSupportedException("No installed Windows OCR language is available.");
    }
}
