using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orient.Infrastructure;
using Orient.Infrastructure.Ai;
using SkiaSharp;

namespace Orient.Tests.Integration;

/// <summary>
/// Live tests against the in-house Ollama server. They render a synthetic display image in memory (clearly a test
/// pattern, not fake transaction data) and check that the real vision model reads it. Skipped automatically when the
/// server is unreachable (set ORIENT_OLLAMA_URL to override the default http://172.16.26.105:11434).
/// </summary>
public class OllamaOcrLiveTests
{
    private static OllamaVisionClient Client() =>
        new(new HttpClient { Timeout = TimeSpan.FromMinutes(4) },
            Options.Create(new OllamaOptions { BaseUrl = Environment.GetEnvironmentVariable("ORIENT_OLLAMA_URL") ?? "http://172.16.26.105:11434" }),
            NullLogger<OllamaVisionClient>.Instance);

    [Fact]
    public async Task Vision_model_reads_pump_display_values()
    {
        var client = Client();
        if (!await client.IsAvailableAsync()) { Assert.Skip("Ollama server not reachable."); }

        var jpeg = Render(new[] { "SALE  Rs  2000.49", "VOLUME  L  21.12", "PRICE  Rs/L  94.72" });
        var result = await client.ReadAsync(OcrDocumentKind.PumpDisplay, jpeg);

        Assert.True(result.Success, result.Error + " | " + result.RawResponse);
        Assert.Equal(94.72m, result.Rate);
        Assert.Equal(21.12m, result.Quantity);
        Assert.Equal(2000.49m, result.Amount);
    }

    [Fact]
    public async Task Vision_model_reads_number_plate()
    {
        var client = Client();
        if (!await client.IsAvailableAsync()) { Assert.Skip("Ollama server not reachable."); }

        var jpeg = Render(new[] { "DL 3C AB 1234" }, plate: true);
        var result = await client.ReadAsync(OcrDocumentKind.NumberPlate, jpeg);

        Assert.True(result.Success, result.Error + " | " + result.RawResponse);
        Assert.Equal("DL3CAB1234", result.VehicleNumber);
    }

    private static byte[] Render(string[] lines, bool plate = false)
    {
        using var bmp = new SKBitmap(900, plate ? 220 : 520);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(plate ? SKColors.White : new SKColor(20, 20, 20));
            using var typeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold) ?? SKTypeface.Default;
            using var font = new SKFont(typeface, plate ? 110 : 64);
            using var paint = new SKPaint { Color = plate ? SKColors.Black : new SKColor(255, 80, 60), IsAntialias = true };
            if (plate)
            {
                using var border = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 8 };
                canvas.DrawRect(10, 10, 880, 200, border);
            }
            for (var i = 0; i < lines.Length; i++)
                canvas.DrawText(lines[i], 40, (plate ? 150 : 130) + i * 150, SKTextAlign.Left, font, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 92).ToArray();
    }
}
