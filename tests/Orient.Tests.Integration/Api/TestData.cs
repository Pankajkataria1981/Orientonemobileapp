using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Orient.Contracts;
using Orient.Domain;
using SkiaSharp;

namespace Orient.Tests.Integration.Api;

public static class TestData
{
    public static GeoFix Fix(double lat = 28.6139, double lon = 77.2090, double accuracy = 12, DateTime? at = null) => new()
    {
        Latitude = lat, Longitude = lon, AccuracyMeters = accuracy, FixTimeUtc = at ?? DateTime.UtcNow.AddSeconds(-5), Provider = "fused", IsMock = false
    };

    public static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A real, decodable JPEG test pattern (unique per seed so it never collides with other tests' images).</summary>
    public static byte[] Jpeg(int seed)
    {
        using var bmp = new SKBitmap(96, 96);
        var rnd = new Random(seed);
        for (var y = 0; y < 96; y++)
            for (var x = 0; x < 96; x++)
                bmp.SetPixel(x, y, new SKColor((byte)rnd.Next(256), (byte)((x * 3 + seed) % 256), (byte)((y * 5 + seed * 7) % 256)));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    public static EvidenceRef Evidence(EvidenceKind kind, byte[] bytes, string contentType = "image/jpeg") => new()
    {
        EvidenceId = Guid.NewGuid(), Kind = kind, Sha256 = Sha(bytes), SizeBytes = bytes.Length, ContentType = contentType, CapturedUtc = DateTime.UtcNow.AddMinutes(-1),
        FacesDetected = kind is EvidenceKind.AttendanceSelfie or EvidenceKind.FuelSelfie or EvidenceKind.VisitCheckInSelfie ? 1 : null
    };

    public static AttendanceSubmitRequest Attendance(Guid? id = null, IReadOnlyList<EvidenceRef>? evidence = null) => new()
    {
        AttendanceId = id ?? Guid.NewGuid(), AttendanceType = AttendanceType.CheckIn, Category = AttendanceCategory.FieldDuty,
        DeviceCaptureTimeUtc = DateTime.UtcNow.AddSeconds(-5), Location = Fix(), Signals = new DeviceSignals { BatteryPercent = 80 },
        Evidence = evidence ?? Array.Empty<EvidenceRef>()
    };

    public static OcrValue Ocr(string value, string? detected = null) => new() { FinalValue = value, DetectedText = detected ?? value, Confidence = 0.95, Source = OcrSource.Device };

    public static MultipartFormDataContent Upload(EvidenceRef e, OwnerType owner, Guid ownerId, byte[] bytes, string fileName = "photo.jpg", string? sha = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(((int)owner).ToString()), "ownerType" },
            { new StringContent(ownerId.ToString()), "ownerId" },
            { new StringContent(((int)e.Kind).ToString()), "kind" },
            { new StringContent(sha ?? e.Sha256), "sha256" },
            { new StringContent(e.CapturedUtc.ToString("O")), "capturedUtc" }
        };
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", fileName);
        return form;
    }

    public static async Task<string?> CodeAsync(this HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrEmpty(text)) return null;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    public static Task<HttpResponseMessage> PostJson<T>(this HttpClient c, string url, T body) => c.PostAsJsonAsync(url, body, ApiFixture.Json);
    public static async Task<T> Read<T>(this HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<T>(ApiFixture.Json))!;
}
