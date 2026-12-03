using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orient.Infrastructure.Ai;

/// <summary>
/// Fast on-network OCR tier backed by the PaddleOCR service (tools/paddle-ocr-service). It POSTs the image to the
/// service's <c>/ocr</c> endpoint, which returns the SAME JSON shape the Ollama vision model produces, so the reply is
/// parsed by the shared <see cref="OllamaVisionClient.Parse"/>. No image leaves the network and none is persisted.
/// Selfie face-counting is not text OCR, so that kind is reported unavailable and the caller falls through to Ollama.
/// </summary>
public sealed class PaddleOcrVisionClient(HttpClient http, IOptions<PaddleOcrOptions> options, ILogger<PaddleOcrVisionClient> logger) : IVisionOcrClient
{
    private readonly PaddleOcrOptions _o = options.Value;
    private const string Model = "paddleocr";

    private string? TransportProblem()
    {
        if (!_o.IsInsecureTransport()) return null;
        if (_o.RequireHttps) return "PaddleOcr:RequireHttps is set but PaddleOcr:BaseUrl is plain http:// on the network; fast OCR tier skipped.";
        return null; // allowed, but a warning is logged once on first read (see ReadAsync)
    }

    private static int _transportWarned;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!_o.Enabled || string.IsNullOrWhiteSpace(_o.BaseUrl) || TransportProblem() is not null) return false;
        try
        {
            using var resp = await http.GetAsync(new Uri(new Uri(_o.BaseUrl), "/health"), ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default)
    {
        if (!_o.Enabled || string.IsNullOrWhiteSpace(_o.BaseUrl))
            return new VisionOcrResult { Success = false, Error = "PaddleOcr disabled", Model = Model };
        if (TransportProblem() is { } refused)
            return new VisionOcrResult { Success = false, Error = refused, Model = Model };
        // Only text-document kinds; a selfie face/screen check is left to Ollama.
        if (kind is OcrDocumentKind.SelfieCheck)
            return new VisionOcrResult { Success = false, Error = "PaddleOcr: unsupported kind " + kind, Model = Model };
        if (_o.IsInsecureTransport() && Interlocked.Exchange(ref _transportWarned, 1) == 0)
            logger.LogWarning("Evidence images are sent to the PaddleOCR tier at {BaseUrl} over unencrypted HTTP. Put it behind TLS " +
                              "and set PaddleOcr:BaseUrl to https:// with PaddleOcr:RequireHttps=true.", _o.BaseUrl);

        string raw = "";
        try
        {
            using var content = new MultipartFormDataContent();
            var image = new ByteArrayContent(jpeg);
            image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            content.Add(image, "file", "capture.jpg");
            content.Add(new StringContent(kind.ToString(), System.Text.Encoding.ASCII), "kind");

            using var resp = await http.PostAsync(new Uri(new Uri(_o.BaseUrl), "/ocr"), content, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            // 422 = "unsupported kind" (treated as a clean miss so Ollama is tried); any other non-success is an outage.
            if (!resp.IsSuccessStatusCode)
                return new VisionOcrResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}", Model = Model, RawResponse = Truncate(raw) };

            return OllamaVisionClient.Parse(kind, raw, Model);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation("Fast OCR tier failed for {Kind} ({Err}); using Ollama.", kind, ex.Message);
            return new VisionOcrResult { Success = false, Error = ex.GetType().Name + ": " + ex.Message, Model = Model, RawResponse = Truncate(raw) };
        }
    }

    private static string Truncate(string s) => s.Length <= 4000 ? s : s[..4000];
}
