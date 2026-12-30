using System.Drawing.Imaging;
using System.Drawing.Text;
using DeskPilot.Windowing;

internal static partial class Program
{
    private static async Task CheckOcrAsync()
    {
        var mixed = Render(900, 240, 48, ("中文测试", 40, 20), ("HELLO WORLD", 100, 130));
        await Expect<OperationCanceledException>(() => Desktop.ReadTextAsync(mixed, new CancellationToken(true)));
        await Expect<InvalidDataException>(() => Read(mixed with { Width = mixed.Width + 1 }));
        await Expect<InvalidDataException>(() => Read(mixed with { Png = [] }));
        await Expect<InvalidDataException>(() => Read(mixed with { Width = 8192, Height = 8192 }));
        var page = await Read(mixed);
        Check(!page.Truncated && page.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase),
            "Chinese OCR engine preference (requires the Windows Chinese OCR language)");
        CheckLine(page, "中文测试", new Rectangle(30, 15, 220, 80));
        CheckLine(page, "HELLOWORLD", new Rectangle(90, 125, 405, 80));

        var wide = Render(6000, 420, 72, ("WINDOWS", 4500, 230));
        using var stop = new CancellationTokenSource();
        var pending = Desktop.ReadTextAsync(wide, stop.Token);
        stop.Cancel();
        await Expect<OperationCanceledException>(() => pending);
        CheckLine(await Read(wide), "WINDOWS", new Rectangle(4485, 220, 425, 110));
        var dense = Render(320, 4096, 11, Enumerable.Range(0, 270)
            .Select(i => ("TEST LINE 12345", 16, 5 + 15 * i)).ToArray());
        var limited = await Read(dense);
        Check(limited.Truncated && limited.Lines.Count == 256, $"OCR line limit and truncation ({limited.Lines.Count})");
        Console.WriteLine("PASS: in-memory mixed Chinese/English OCR, PNG-relative boxes, rescaling, limits and cancellation");
    }

    private static Task<OcrPage> Read(Frame frame) => Desktop.ReadTextAsync(frame, CancellationToken.None);

    private static Frame Render(int width, int height, int fontSize, params (string Text, int X, int Y)[] lines)
    {
        using var image = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(image))
        using (var font = new Font("Microsoft YaHei", fontSize, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            foreach (var (text, x, y) in lines)
                graphics.DrawString(text, font, Brushes.Black, x, y);
        }
        using var bytes = new MemoryStream();
        image.Save(bytes, ImageFormat.Png);
        return new Frame(bytes.ToArray(), width, height, -1400, 230);
    }

    private static void CheckLine(OcrPage page, string text, Rectangle region)
    {
        var line = page.Lines.FirstOrDefault(l =>
            string.Equals(l.Text.Replace(" ", ""), text, StringComparison.OrdinalIgnoreCase));
        Check(line != null, "synthetic text recognition");
        var box = new Rectangle(line!.X, line.Y, line.Width, line.Height);
        Check(region.Contains(box) && box.Width > region.Width / 2 && box.Height > region.Height / 4,
            $"line bounds at original PNG scale: {box} within {region}");
    }
}
