using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orient.Infrastructure.Ai;

public enum OcrDocumentKind { NumberPlate, Odometer, PumpDisplay, Receipt, SelfieCheck }

/// <summary>Fields extracted by the server vision model. All values are as read; null when not visible.</summary>
public sealed record VisionOcrResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string Model { get; init; } = "";
    public string RawResponse { get; init; } = "";
    public string? VehicleNumber { get; init; }
    public decimal? Odometer { get; init; }
    public decimal? Rate { get; init; }
    public decimal? Quantity { get; init; }
    public decimal? Amount { get; init; }
    public string? BillNumber { get; init; }
    public string? BillDate { get; init; }
    public string? StationName { get; init; }
    public int? FaceCount { get; init; }
    public bool? LooksLikePhotoOfScreen { get; init; }
    public double? Confidence { get; init; }
}

public interface IVisionOcrClient
{
    Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default);
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
}

/// <summary>
/// Independent server-side OCR using a locally hosted Ollama vision model (default qwen2.5vl:7b on 172.16.26.105).
/// No image ever leaves the organisation's network. Output is constrained to JSON via Ollama's "format" option.
/// Results are advisory: they are compared with what the employee submitted and disagreements are FLAGGED.
/// </summary>
public sealed class OllamaVisionClient(HttpClient http, IOptions<OllamaOptions> options, ILogger<OllamaVisionClient> logger) : IVisionOcrClient
{
    private readonly OllamaOptions _o = options.Value;
    private static int _transportWarned;

    /// <summary>Security review L-06: refuse (RequireHttps) or warn once per process about plain-HTTP transport of evidence images.</summary>
    private string? TransportProblem()
    {
        if (!_o.IsInsecureTransport()) return null;
        if (_o.RequireHttps) return "Ollama:RequireHttps is set but Ollama:BaseUrl is plain http:// on the network; server OCR skipped.";
        if (Interlocked.Exchange(ref _transportWarned, 1) == 0)
            logger.LogWarning("Evidence images are sent to Ollama at {BaseUrl} over unencrypted HTTP. Put Ollama behind a TLS reverse proxy " +
                              "(docs/DEPLOYMENT.md) and set Ollama:BaseUrl to https:// and Ollama:RequireHttps=true.", _o.BaseUrl);
        return null;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!_o.Enabled || TransportProblem() is not null) return false;
        try
        {
            using var resp = await http.GetAsync(new Uri(new Uri(_o.BaseUrl), "/api/tags"), ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default)
    {
        if (!_o.Enabled) return new VisionOcrResult { Success = false, Error = "Ollama disabled", Model = _o.VisionModel };
        if (TransportProblem() is { } refused) return new VisionOcrResult { Success = false, Error = refused, Model = _o.VisionModel };

        var request = new
        {
            model = _o.VisionModel,
            stream = false,
            format = "json",
            keep_alive = _o.KeepAlive,   // unload the model from RAM soon after each batch (configurable); server OCR is advisory
            options = new { temperature = 0 },
            messages = new object[]
            {
                new { role = "system", content = "You are a precise OCR engine for an Indian company's fuel and attendance audit. Read only what is clearly visible. Never guess. Use null for anything not clearly readable. Reply with JSON only." },
                new { role = "user", content = Prompt(kind), images = new[] { Convert.ToBase64String(jpeg) } }
            }
        };

        string raw = "";
        try
        {
            using var resp = await http.PostAsJsonAsync(new Uri(new Uri(_o.BaseUrl), "/api/chat"), request, Json, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new VisionOcrResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}", Model = _o.VisionModel, RawResponse = Truncate(raw) };

            using var doc = JsonDocument.Parse(raw);
            var content = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
            return Parse(kind, content, _o.VisionModel);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Server OCR failed for {Kind}", kind);
            return new VisionOcrResult { Success = false, Error = ex.GetType().Name + ": " + ex.Message, Model = _o.VisionModel, RawResponse = Truncate(raw) };
        }
    }

    public static string Prompt(OcrDocumentKind kind) => kind switch
    {
        OcrDocumentKind.NumberPlate =>
            "Read the Indian vehicle registration number plate in this photo. The plate may be a SINGLE horizontal line (typical for cars) OR stacked on TWO lines (common on trucks, vans and other commercial vehicles): when it is two lines, read the TOP line first, then the BOTTOM line, and join them into one continuous string. The photo may be rotated, tilted or at an angle — mentally rotate it so the text is upright before reading. A valid plate is 2 letters (state code), 1 or 2 digits (RTO code), 1 to 3 letters (series), then 4 digits. Ignore the small 'IND' text, the hologram, the state emblem, and any painted names or slogans around the plate — return only the registration itself. Return {\"vehicle_number\": string|null, \"confidence\": number 0-1}. Use upper case, no spaces.",
        OcrDocumentKind.Odometer =>
            "Read the vehicle odometer (total km, not trip meter) in this photo. Return {\"odometer_km\": number|null, \"confidence\": number 0-1}.",
        OcrDocumentKind.PumpDisplay =>
            "This is a fuel dispenser display in India. Read the price per unit (rate in rupees), the volume/quantity dispensed and the sale amount in rupees. Return {\"rate\": number|null, \"quantity\": number|null, \"amount\": number|null, \"photo_of_a_screen_or_printout\": boolean, \"confidence\": number 0-1}.",
        OcrDocumentKind.Receipt =>
            "This is a fuel bill/receipt from an Indian fuel station. Return {\"bill_number\": string|null, \"bill_date\": \"yyyy-MM-dd\"|null, \"station_name\": string|null, \"vehicle_number\": string|null, \"rate\": number|null, \"quantity\": number|null, \"amount\": number|null, \"confidence\": number 0-1}.",
        OcrDocumentKind.SelfieCheck =>
            "Count clearly visible real human faces in this photo and say whether it appears to be a photo of a screen or printed photo rather than a live person. Return {\"face_count\": integer, \"photo_of_a_screen_or_printout\": boolean, \"confidence\": number 0-1}.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Parses the model's JSON reply tolerantly (numbers may arrive as strings with commas or ₹).</summary>
    public static VisionOcrResult Parse(OcrDocumentKind kind, string content, string model)
    {
        var json = ExtractJsonObject(content);
        if (json is null) return new VisionOcrResult { Success = false, Error = "Model returned no JSON", Model = model, RawResponse = Truncate(content) };

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new VisionOcrResult
        {
            Success = true,
            Model = model,
            RawResponse = Truncate(content),
            VehicleNumber = Str(root, "vehicle_number") is { } v ? Orient.Domain.VehicleNumber.Normalize(v) : null,
            Odometer = Num(root, "odometer_km"),
            Rate = Num(root, "rate"),
            Quantity = Num(root, "quantity"),
            Amount = Num(root, "amount"),
            BillNumber = Str(root, "bill_number"),
            BillDate = Str(root, "bill_date"),
            StationName = Str(root, "station_name"),
            FaceCount = Num(root, "face_count") is { } f ? (int)f : null,
            LooksLikePhotoOfScreen = root.TryGetProperty("photo_of_a_screen_or_printout", out var s) && s.ValueKind is JsonValueKind.True or JsonValueKind.False ? s.GetBoolean() : null,
            Confidence = Num(root, "confidence") is { } c ? (double)c : null
        };
    }

    private static string? ExtractJsonObject(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        return start >= 0 && end > start ? content[start..(end + 1)] : null;
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()) ? e.GetString()!.Trim() : null;

    private static decimal? Num(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDecimal(out var d)) return d;
        if (e.ValueKind == JsonValueKind.String)
        {
            var cleaned = Regex.Replace(e.GetString() ?? "", @"[^\d.\-]", "");
            if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return null;
    }

    private static string Truncate(string s) => s.Length <= 4000 ? s : s[..4000];
}
