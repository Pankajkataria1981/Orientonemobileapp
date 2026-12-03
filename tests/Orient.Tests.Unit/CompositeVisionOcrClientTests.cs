using Microsoft.Extensions.Logging.Abstractions;
using Orient.Infrastructure;
using Orient.Infrastructure.Ai;

namespace Orient.Tests.Unit;

/// <summary>
/// The composite OCR client routes to a primary endpoint and fails over to a fallback only when the primary is an
/// outage (not merely "nothing legible") — or, with FallbackOnLowConfidence, on a low-confidence read.
/// </summary>
public class CompositeVisionOcrClientTests
{
    private sealed class FakeVision(VisionOcrResult result, bool available = true) : IVisionOcrClient
    {
        public int Calls { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(available);
        public Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private static CompositeVisionOcrClient Make(IVisionOcrClient primary, IVisionOcrClient? fallback,
        bool lowConfFailover = false, double threshold = 0.5) =>
        new(primary, fallback, lowConfFailover, threshold, NullLogger<CompositeVisionOcrClient>.Instance);

    private static Task<VisionOcrResult> Read(CompositeVisionOcrClient c) => c.ReadAsync(OcrDocumentKind.NumberPlate, Array.Empty<byte>());

    [Fact]
    public async Task Primary_success_is_used_and_the_fallback_is_not_called()
    {
        var fallback = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "FB" });
        var c = Make(new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "DL1", Confidence = 0.95 }), fallback);
        var r = await Read(c);
        Assert.Equal("DL1", r.VehicleNumber);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task An_unavailable_primary_fails_over_to_the_fallback()
    {
        var fallback = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "FB" });
        var c = Make(new FakeVision(new VisionOcrResult { Success = false, Error = "HTTP 503" }), fallback);
        var r = await Read(c);
        Assert.True(r.Success);
        Assert.Equal("FB", r.VehicleNumber);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task With_no_fallback_the_primary_result_is_returned_as_is()
    {
        var c = Make(new FakeVision(new VisionOcrResult { Success = false, Error = "HTTP 503" }), fallback: null);
        var r = await Read(c);
        Assert.False(r.Success);
        Assert.Equal("HTTP 503", r.Error);
    }

    [Fact]
    public async Task A_nothing_legible_read_does_not_fail_over()
    {
        // "Model returned no JSON" is a successful read that found nothing — not an outage — so the fallback is not tried.
        var fallback = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "FB" });
        var c = Make(new FakeVision(new VisionOcrResult { Success = false, Error = "Model returned no JSON" }), fallback);
        var r = await Read(c);
        Assert.Equal(0, fallback.Calls);
        Assert.StartsWith("Model returned no JSON", r.Error);
    }

    [Fact]
    public async Task Low_confidence_fails_over_only_when_enabled()
    {
        VisionOcrResult Weak() => new() { Success = true, VehicleNumber = "DL1", Confidence = 0.2 };
        var strong = new VisionOcrResult { Success = true, VehicleNumber = "FB", Confidence = 0.9 };

        var fb1 = new FakeVision(strong);
        var off = await Read(Make(new FakeVision(Weak()), fb1, lowConfFailover: false));
        Assert.Equal("DL1", off.VehicleNumber);
        Assert.Equal(0, fb1.Calls);

        var fb2 = new FakeVision(strong);
        var on = await Read(Make(new FakeVision(Weak()), fb2, lowConfFailover: true, threshold: 0.5));
        Assert.Equal("FB", on.VehicleNumber);
        Assert.Equal(1, fb2.Calls);
    }

    // The two-PaddleOCR topology the DI builds: fastTier = (VM, office) availability-only; whole = (fastTier, Ollama) low-conf.
    private static CompositeVisionOcrClient TwoPaddle(IVisionOcrClient vm, IVisionOcrClient office, IVisionOcrClient ollama)
    {
        var fastTier = Make(vm, office, lowConfFailover: false);
        return Make(fastTier, ollama, lowConfFailover: true, threshold: 0.5);
    }

    [Fact]
    public async Task Vm_down_uses_the_office_standby_not_ollama()
    {
        var vm = new FakeVision(new VisionOcrResult { Success = false, Error = "HTTP 503" }, available: false);
        var office = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OFFICE", Confidence = 0.9 });
        var ollama = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OLLAMA", Confidence = 0.9 });
        var r = await Read(TwoPaddle(vm, office, ollama));
        Assert.Equal("OFFICE", r.VehicleNumber);
        Assert.Equal(1, office.Calls);
        Assert.Equal(0, ollama.Calls);
    }

    [Fact]
    public async Task Vm_low_confidence_skips_the_office_standby_and_goes_to_ollama()
    {
        // Same model on the office box would give the same weak read, so a low-confidence VM read must NOT try it.
        var vm = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "WEAK", Confidence = 0.2 });
        var office = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OFFICE", Confidence = 0.9 });
        var ollama = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OLLAMA", Confidence = 0.95 });
        var r = await Read(TwoPaddle(vm, office, ollama));
        Assert.Equal("OLLAMA", r.VehicleNumber);
        Assert.Equal(0, office.Calls);
        Assert.Equal(1, ollama.Calls);
    }

    [Fact]
    public async Task Vm_confident_read_stops_at_the_fast_tier()
    {
        var vm = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "VM", Confidence = 0.95 });
        var office = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OFFICE", Confidence = 0.9 });
        var ollama = new FakeVision(new VisionOcrResult { Success = true, VehicleNumber = "OLLAMA", Confidence = 0.9 });
        var r = await Read(TwoPaddle(vm, office, ollama));
        Assert.Equal("VM", r.VehicleNumber);
        Assert.Equal(0, office.Calls);
        Assert.Equal(0, ollama.Calls);
    }
}
