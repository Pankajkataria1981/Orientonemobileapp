namespace Orient.Mobile.Core;

/// <summary>Result of the on-device image quality checks.</summary>
public sealed record ImageQuality(double LaplacianVariance, double SharpnessScore, double MeanBrightness, double BrightnessScore)
{
    public bool IsSharpEnough(double minScore = 0.35) => SharpnessScore >= minScore;
    /// <summary>Brightness in [0,1]; too dark &lt; 0.18, over-exposed &gt; 0.90.</summary>
    public bool IsTooDark => MeanBrightness < 0.18;
    public bool IsOverExposed => MeanBrightness > 0.90;
}

/// <summary>
/// Pure image math on 8-bit grayscale buffers (row-major, width*height). No platform dependencies:
/// the Android layer decodes/downscales the JPEG and passes the luminance bytes here.
/// </summary>
public static class ImageMath
{
    /// <summary>Variance of Laplacian at which an image is considered fully sharp (score 1.0) for ~512 px images.</summary>
    public const double SharpReferenceVariance = 250.0;

    /// <summary>ITU-R BT.601 luma from packed ARGB (Android Bitmap.getPixels order).</summary>
    public static byte[] ArgbToGray(ReadOnlySpan<int> argb)
    {
        var gray = new byte[argb.Length];
        for (var i = 0; i < argb.Length; i++)
        {
            var p = argb[i];
            var r = (p >> 16) & 0xFF;
            var g = (p >> 8) & 0xFF;
            var b = p & 0xFF;
            gray[i] = (byte)((299 * r + 587 * g + 114 * b) / 1000);
        }
        return gray;
    }

    /// <summary>Variance of the 4-neighbour Laplacian (classic focus measure; higher = sharper).</summary>
    public static double LaplacianVariance(ReadOnlySpan<byte> gray, int width, int height)
    {
        if (width < 3 || height < 3 || gray.Length < width * height) return 0;
        double sum = 0, sumSq = 0;
        long n = 0;
        for (var y = 1; y < height - 1; y++)
        {
            var row = y * width;
            for (var x = 1; x < width - 1; x++)
            {
                var i = row + x;
                var lap = gray[i - width] + gray[i + width] + gray[i - 1] + gray[i + 1] - 4 * gray[i];
                sum += lap;
                sumSq += (double)lap * lap;
                n++;
            }
        }
        if (n == 0) return 0;
        var mean = sum / n;
        return Math.Max(0, sumSq / n - mean * mean);
    }

    /// <summary>Mean luminance normalised to [0,1].</summary>
    public static double MeanBrightness(ReadOnlySpan<byte> gray)
    {
        if (gray.IsEmpty) return 0;
        long total = 0;
        foreach (var g in gray) total += g;
        return total / (255.0 * gray.Length);
    }

    public static ImageQuality Evaluate(ReadOnlySpan<byte> gray, int width, int height)
    {
        var variance = LaplacianVariance(gray, width, height);
        var brightness = MeanBrightness(gray);
        var sharpness = Math.Clamp(variance / SharpReferenceVariance, 0, 1);
        // Brightness score: 1.0 in the comfortable band 0.3..0.75, falling off linearly outside.
        double bScore = brightness switch
        {
            < 0.30 => Math.Clamp(brightness / 0.30, 0, 1),
            > 0.75 => Math.Clamp((1 - brightness) / 0.25, 0, 1),
            _ => 1.0
        };
        return new ImageQuality(variance, sharpness, brightness, bScore);
    }

    /// <summary>Target size that keeps aspect ratio and fits within maxDimension (never upscales).</summary>
    public static (int Width, int Height) FitWithin(int width, int height, int maxDimension)
    {
        if (width <= 0 || height <= 0) return (0, 0);
        var longest = Math.Max(width, height);
        if (longest <= maxDimension) return (width, height);
        var scale = (double)maxDimension / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
