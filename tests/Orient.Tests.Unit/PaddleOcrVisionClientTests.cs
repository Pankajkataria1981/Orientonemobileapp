using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orient.Infrastructure;
using Orient.Infrastructure.Ai;

namespace Orient.Tests.Unit;

/// <summary>
/// The PaddleOCR fast tier posts the image to the service and parses the service's JSON (the same shape Ollama
/// returns). Selfie checks are not text OCR, so they are reported unavailable and the caller falls through to Ollama.
/// </summary>
public class PaddleOcrVisionClientTests
{
    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? LastPath { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            LastPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static PaddleOcrVisionClient Make(StubHandler handler) =>
        new(new HttpClient(handler), Options.Create(new PaddleOcrOptions { Enabled = true, BaseUrl = "http://100.64.0.1:8099" }),
            NullLogger<PaddleOcrVisionClient>.Instance);

    // Helper (not a [Fact]) so ReadAsync is not called directly inside a test method (xUnit1051).
    private static Task<VisionOcrResult> Read(IVisionOcrClient c, OcrDocumentKind kind, params byte[] jpeg) => c.ReadAsync(kind, jpeg);

    [Fact]
    public async Task Parses_the_service_plate_json()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"vehicle_number":"DL3SFU1022","confidence":0.88}""");
        var r = await Read(Make(handler), OcrDocumentKind.NumberPlate, 1, 2, 3);
        Assert.True(r.Success);
        Assert.Equal("DL3SFU1022", r.VehicleNumber);
        Assert.Equal(0.88, r.Confidence);
        Assert.Equal("/ocr", handler.LastPath);
    }

    [Fact]
    public async Task Selfie_check_is_unsupported_and_never_calls_the_service()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");
        var r = await Read(Make(handler), OcrDocumentKind.SelfieCheck, 1);
        Assert.False(r.Success);
        Assert.True(CompositeVisionOcrClient.IsUnavailable(r)); // so the composite fails over to Ollama
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Disabled_client_reads_nothing()
    {
        var client = new PaddleOcrVisionClient(new HttpClient(new StubHandler(HttpStatusCode.OK, "{}")),
            Options.Create(new PaddleOcrOptions { Enabled = false, BaseUrl = "http://x" }), NullLogger<PaddleOcrVisionClient>.Instance);
        var r = await Read(client, OcrDocumentKind.NumberPlate, 1);
        Assert.False(r.Success);
        Assert.Equal("PaddleOcr disabled", r.Error);
    }

    [Fact]
    public async Task A_service_error_is_an_outage_so_the_tier_fails_over()
    {
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, "down");
        var r = await Read(Make(handler), OcrDocumentKind.Receipt, 1);
        Assert.False(r.Success);
        Assert.True(CompositeVisionOcrClient.IsUnavailable(r));
    }

    [Fact]
    public async Task A_weak_paddle_read_fails_over_to_ollama_in_the_composite()
    {
        // Paddle reads a plate but with low confidence; with FallbackOnLowConfidence the deep Ollama read is used.
        var paddle = Make(new StubHandler(HttpStatusCode.OK, """{"vehicle_number":"DL1","confidence":0.2}"""));
        var ollama = new FakeStrong("DL10CK2977");
        var composite = new CompositeVisionOcrClient(paddle, ollama, fallbackOnLowConfidence: true, fallbackConfidenceThreshold: 0.5,
            NullLogger<CompositeVisionOcrClient>.Instance);
        var r = await Read(composite, OcrDocumentKind.NumberPlate, 1);
        Assert.Equal("DL10CK2977", r.VehicleNumber);
        Assert.Equal(1, ollama.Calls);
    }

    private sealed class FakeStrong(string plate) : IVisionOcrClient
    {
        public int Calls { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new VisionOcrResult { Success = true, VehicleNumber = plate, Confidence = 0.95 });
        }
    }
}
