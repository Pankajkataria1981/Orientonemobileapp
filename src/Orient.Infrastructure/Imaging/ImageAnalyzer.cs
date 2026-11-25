using System.Numerics;
using SkiaSharp;

namespace Orient.Infrastructure.Imaging;

public enum DetectedFileType { Unknown, Jpeg, Png, Pdf, M4a, Apk }

public sealed record ImageInspection(bool IsValid, string? Error, int Width, int Height, double Sharpness, double Brightness, long PerceptualHash, byte[]? Sanitized);

/// <summary>
/// Server-side file safety and image analysis:
/// - detects real file type from magic bytes (never trusts extension or Content-Type)
/// - fully decodes images and re-encodes to a clean JPEG (drops EXIF/ICC/trailing payloads/polyglots)
/// - computes a 64-bit difference hash (dHash) for near-duplicate detection, plus sharpness/brightness.
/// </summary>
public static class ImageAnalyzer
{
    public const int MaxSourceDimension = 10000;
    public const long MaxSourcePixels = 50_000_000;

    public static DetectedFileType DetectType(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return DetectedFileType.Jpeg;
        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return DetectedFileType.Png;
        if (head.Length >= 5 && head[..5].SequenceEqual("%PDF-"u8)) return DetectedFileType.Pdf;
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8)) return DetectedFileType.M4a;
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04) return DetectedFileType.Apk; // ZIP container
        return DetectedFileType.Unknown;
    }

    /// <summary>Very conservative PDF screening: rejects PDFs carrying JavaScript, launch actions or embedded files.</summary>
    public static bool IsPdfSafe(ReadOnlySpan<byte> pdf)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        string[] dangerous = { "/JavaScript", "/JS", "/Launch", "/EmbeddedFile", "/OpenAction", "/AA", "/RichMedia", "/XFA" };
        return !dangerous.Any(d => text.Contains(d, StringComparison.Ordinal));
    }

    public static ImageInspection Inspect(byte[] data, int maxDimension = 4096, int reencodeQuality = 90)
    {
        var type = DetectType(data);
        if (type is not (DetectedFileType.Jpeg or DetectedFileType.Png))
            return new ImageInspection(false, "Not a JPEG or PNG image.", 0, 0, 0, 0, 0, null);

        // Security review M-03: read dimensions from the header BEFORE allocating pixels, so a small file that declares a
        // huge image (decompression bomb) is rejected without decoding. Phone cameras are well below 50 MP.
        using (var probe = new SKMemoryStream(data))
        using (var codec = SKCodec.Create(probe))
        {
            if (codec is null)
                return new ImageInspection(false, "Image could not be decoded.", 0, 0, 0, 0, 0, null);
            var info = codec.Info;
            if (info.Width < 32 || info.Height < 32)
                return new ImageInspection(false, "Image is too small.", info.Width, info.Height, 0, 0, 0, null);
            if (info.Width > MaxSourceDimension || info.Height > MaxSourceDimension || (long)info.Width * info.Height > MaxSourcePixels)
                return new ImageInspection(false, "Image dimensions are too large.", info.Width, info.Height, 0, 0, 0, null);
        }

        using var bitmap = SKBitmap.Decode(data);
        if (bitmap is null)
            return new ImageInspection(false, "Image could not be decoded.", 0, 0, 0, 0, 0, null);

        SKBitmap working = bitmap;
        SKBitmap? resized = null;
        var largest = Math.Max(bitmap.Width, bitmap.Height);
        if (largest > maxDimension)
        {
            var scale = maxDimension / (double)largest;
            resized = bitmap.Resize(new SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            working = resized ?? bitmap;
        }

        try
        {
            using var image = SKImage.FromBitmap(working);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, reencodeQuality);
            var sanitized = encoded.ToArray();
            var (sharp, bright) = Quality(working);
            return new ImageInspection(true, null, working.Width, working.Height, sharp, bright, DHash(working), sanitized);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>64-bit dHash: resize to 9x8 grayscale, compare horizontally adjacent pixels.</summary>
    public static long DHash(SKBitmap source)
    {
        using var small = source.Resize(new SKImageInfo(9, 8, SKColorType.Rgba8888), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                if (Luma(small.GetPixel(x, y)) > Luma(small.GetPixel(x + 1, y))) hash |= 1UL << bit;
                bit++;
            }
        return unchecked((long)hash);
    }

    public static int HammingDistance(long a, long b) => BitOperations.PopCount(unchecked((ulong)(a ^ b)));

    /// <summary>Sharpness = variance of a 4-neighbour Laplacian on a 256px grayscale copy (higher = sharper). Brightness = mean luma 0..1.</summary>
    public static (double Sharpness, double Brightness) Quality(SKBitmap source)
    {
        var scale = 256.0 / Math.Max(source.Width, source.Height);
        var w = Math.Max(16, (int)(source.Width * Math.Min(1, scale)));
        var h = Math.Max(16, (int)(source.Height * Math.Min(1, scale)));
        using var small = source.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        var gray = new double[w * h];
        double sum = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var l = Luma(small.GetPixel(x, y));
                gray[y * w + x] = l;
                sum += l;
            }

        double lapSum = 0, lapSq = 0;
        var n = 0;
        for (var y = 1; y < h - 1; y++)
            for (var x = 1; x < w - 1; x++)
            {
                var i = y * w + x;
                var lap = gray[i - 1] + gray[i + 1] + gray[i - w] + gray[i + w] - 4 * gray[i];
                lapSum += lap; lapSq += lap * lap; n++;
            }
        var mean = lapSum / Math.Max(1, n);
        var variance = lapSq / Math.Max(1, n) - mean * mean;
        return (Math.Round(variance, 2), Math.Round(sum / (w * h) / 255.0, 3));
    }

    private static double Luma(SKColor c) => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
}
