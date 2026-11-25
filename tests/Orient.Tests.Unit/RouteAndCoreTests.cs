using Orient.Application.Tracking;
using Orient.Domain;
using Orient.Infrastructure.Ai;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Imaging;
using SkiaSharp;

namespace Orient.Tests.Unit;

public class RouteAnalyzerTests
{
    private static readonly DateTime T0 = new(2026, 11, 17, 3, 0, 0, DateTimeKind.Utc);

    private static RawPoint P(int minute, double lat, double lon, double acc = 10, bool mock = false) =>
        new(Guid.NewGuid(), lat, lon, acc, null, null, T0.AddMinutes(minute), 80, mock);

    [Fact]
    public void Route_is_split_at_gaps_and_distance_excludes_gap()
    {
        var pts = new[]
        {
            P(0, 28.6000, 77.2000), P(5, 28.6045, 77.2000), // ~500 m
            // 60-minute gap, employee "jumps" 10 km — must not be drawn or counted
            P(65, 28.6945, 77.2000), P(70, 28.6990, 77.2000) // ~500 m
        };
        var route = RouteAnalyzer.Build(1, T0, T0.AddMinutes(75), pts, new[] { new DiagnosticEvent(T0.AddMinutes(30), TrackingEventType.GpsUnavailable) },
            new RouteOptions { GapThreshold = TimeSpan.FromMinutes(15) });

        Assert.Equal(2, route.Points.Select(p => p.Segment).Distinct().Count());
        var gap = Assert.Single(route.Gaps);
        Assert.Equal(60, gap.Minutes);
        Assert.Equal("GpsUnavailable", gap.Reason);
        Assert.InRange(route.GpsDistanceKm, 0.9, 1.1);
    }

    [Fact]
    public void Poor_accuracy_mock_and_impossible_jumps_do_not_add_distance()
    {
        var pts = new[]
        {
            P(0, 28.6000, 77.2000), P(1, 28.7000, 77.2000, acc: 500), // poor accuracy
            P(2, 28.9000, 77.2000, mock: true),                        // mock
            P(3, 28.6000, 77.2000)
        };
        var route = RouteAnalyzer.Build(1, T0, T0.AddMinutes(3), pts);
        Assert.Equal(0, route.GpsDistanceKm);
        Assert.Equal(4, route.Points.Count); // still displayed, flagged
    }

    [Fact]
    public void Stops_are_detected()
    {
        var pts = Enumerable.Range(0, 5).Select(i => P(i * 5, 28.6000 + i * 0.00005, 77.2000)).ToList();
        pts.Add(P(30, 28.6200, 77.2000));
        var route = RouteAnalyzer.Build(1, T0, T0.AddMinutes(30), pts);
        var stop = Assert.Single(route.Stops);
        Assert.Equal(20, stop.Minutes);
    }

    [Theory]
    [InlineData(false, 60, 30, LiveTrackingStatus.DutyEnded)]
    [InlineData(true, 60, 30, LiveTrackingStatus.TrackingActive)]
    [InlineData(true, 500, 1, LiveTrackingStatus.LocationFresh)]
    [InlineData(true, 1200, 1, LiveTrackingStatus.LocationStale)]
    [InlineData(true, 60, 120, LiveTrackingStatus.Offline)]
    public void Live_status_never_presents_old_location_as_current(bool onDuty, int fixAgeSec, int contactAgeMin, LiveTrackingStatus expected)
    {
        var now = T0;
        var (status, _) = LiveStatusCalculator.Compute(onDuty, now.AddSeconds(-fixAgeSec), now.AddMinutes(-contactAgeMin), TrackingEventType.Location, now, 300, 2, 60);
        Assert.Equal(expected, status);
    }
}

public class CoreInfrastructureTests
{
    [Fact]
    public void Argon2id_hash_verifies_and_rejects_wrong_password()
    {
        var hasher = new Argon2PasswordHasher();
        var hash = hasher.Hash("Corr3ct-Horse!");
        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=2$", hash);
        Assert.True(hasher.Verify("Corr3ct-Horse!", hash, out var rehash));
        Assert.False(rehash);
        Assert.False(hasher.Verify("corr3ct-horse!", hash, out _));
        Assert.False(hasher.Verify("x", "garbage", out _));
        Assert.NotEqual(hash, hasher.Hash("Corr3ct-Horse!")); // random salt
    }

    [Theory]
    [InlineData("dl 3c ab-1234", "DL3CAB1234", true)]
    [InlineData("HR26DK8337", "HR26DK8337", true)]
    [InlineData("22 BH 1234 AA", "22BH1234AA", true)]
    [InlineData("HELLO", "HELLO", false)]
    public void Vehicle_numbers_normalise(string raw, string normalized, bool valid)
    {
        Assert.Equal(normalized, VehicleNumber.Normalize(raw));
        Assert.Equal(valid, VehicleNumber.LooksValid(raw));
    }

    [Fact]
    public void Fuel_math_tolerance()
    {
        Assert.True(FuelMath.IsConsistent(94.72m, 21.12m, 2000.49m, 1m, out _));
        Assert.False(FuelMath.IsConsistent(94.72m, 21.12m, 2100m, 1m, out var diff));
        Assert.Equal(-99.51m, diff);
        Assert.Equal("kg", FuelMath.UnitFor(FuelType.CNG));
    }

    [Fact]
    public void Haversine_distance_is_accurate()
    {
        // Delhi (Connaught Place) to Noida Sector 18 ≈ 15 km
        var d = GeoMath.DistanceMeters(28.6315, 77.2167, 28.5707, 77.3260);
        Assert.InRange(d, 12000, 14000);
    }

    [Fact]
    public void File_type_detection_uses_magic_bytes()
    {
        Assert.Equal(DetectedFileType.Jpeg, ImageAnalyzer.DetectType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
        Assert.Equal(DetectedFileType.Pdf, ImageAnalyzer.DetectType("%PDF-1.7"u8));
        Assert.Equal(DetectedFileType.Unknown, ImageAnalyzer.DetectType("MZ\x90\0"u8)); // Windows executable
        Assert.False(ImageAnalyzer.IsPdfSafe("%PDF-1.4 /OpenAction << /JS (app.alert(1)) >>"u8));
        Assert.True(ImageAnalyzer.IsPdfSafe("%PDF-1.4 /Type /Page"u8));
    }

    [Fact]
    public void Image_inspection_reencodes_and_perceptual_hash_detects_near_duplicates()
    {
        var original = RenderTestImage(brightnessShift: 0);
        var slightlyEdited = RenderTestImage(brightnessShift: 6);
        var different = RenderTestImage(brightnessShift: 0, mirrored: true);

        var a = ImageAnalyzer.Inspect(original);
        var b = ImageAnalyzer.Inspect(slightlyEdited);
        var c = ImageAnalyzer.Inspect(different);
        Assert.True(a.IsValid);
        Assert.NotNull(a.Sanitized);
        Assert.Equal(DetectedFileType.Jpeg, ImageAnalyzer.DetectType(a.Sanitized));
        Assert.True(ImageAnalyzer.HammingDistance(a.PerceptualHash, b.PerceptualHash) <= 6);
        Assert.True(ImageAnalyzer.HammingDistance(a.PerceptualHash, c.PerceptualHash) > 10);
        Assert.False(ImageAnalyzer.Inspect("not an image"u8.ToArray()).IsValid);
    }

    [Fact]
    public void Decompression_bomb_dimensions_are_rejected_before_decoding()
    {
        // Security review M-03: tiny file (solid colour compresses to a few KB) that declares a huge image.
        using var bmp = new SKBitmap(ImageAnalyzer.MaxSourceDimension + 1, 40);
        bmp.Erase(SKColors.White);
        using var img = SKImage.FromBitmap(bmp);
        var png = img.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        Assert.True(png.Length < 200_000);
        var result = ImageAnalyzer.Inspect(png);
        Assert.False(result.IsValid);
        Assert.Contains("too large", result.Error);
    }

    [Fact]
    public void Ollama_reply_parsing_is_tolerant()
    {
        var r = OllamaVisionClient.Parse(OcrDocumentKind.PumpDisplay, "```json\n{\"rate\":\"₹ 94.72\",\"quantity\":21.12,\"amount\":\"2,000.49\",\"photo_of_a_screen_or_printout\":false,\"confidence\":0.9}\n```", "qwen2.5vl:7b");
        Assert.True(r.Success);
        Assert.Equal(94.72m, r.Rate);
        Assert.Equal(21.12m, r.Quantity);
        Assert.Equal(2000.49m, r.Amount);
        Assert.False(r.LooksLikePhotoOfScreen);
        Assert.False(OllamaVisionClient.Parse(OcrDocumentKind.Odometer, "I cannot read it", "m").Success);
    }

    /// <summary>Synthetic test pattern (gradient + shapes) generated in memory — used only to exercise image maths.</summary>
    private static byte[] RenderTestImage(int brightnessShift, bool mirrored = false)
    {
        using var bmp = new SKBitmap(320, 240);
        using (var canvas = new SKCanvas(bmp))
        {
            for (var x = 0; x < 320; x++)
            {
                var v = (byte)Math.Clamp(x * 255 / 320 + brightnessShift, 0, 255);
                using var p = new SKPaint { Color = new SKColor(v, v, v) };
                canvas.DrawLine(mirrored ? 319 - x : x, 0, mirrored ? 319 - x : x, 240, p);
            }
            using var dark = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(mirrored ? 200 : 40, 60, 80, 120, dark);
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }
}
