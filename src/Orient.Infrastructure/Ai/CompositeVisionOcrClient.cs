using Microsoft.Extensions.Logging;

namespace Orient.Infrastructure.Ai;

/// <summary>
/// Routes server OCR to a <b>primary</b> endpoint (e.g. the office Ollama running the accurate model) and, when that is
/// unavailable — or, if <see cref="OllamaOptions.FallbackOnLowConfidence"/> is set, when it reads with low confidence —
/// to an optional <b>fallback</b> endpoint (e.g. a small local standby model). Server OCR is advisory, so if both are
/// unreachable the caller simply records <c>SERVER_OCR_UNAVAILABLE</c> and retries. With no fallback configured this
/// behaves exactly like the primary client.
/// </summary>
public sealed class CompositeVisionOcrClient(
    IVisionOcrClient primary,
    IVisionOcrClient? fallback,
    bool fallbackOnLowConfidence,
    double fallbackConfidenceThreshold,
    ILogger<CompositeVisionOcrClient> logger) : IVisionOcrClient
{
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => await primary.IsAvailableAsync(ct) || (fallback is not null && await fallback.IsAvailableAsync(ct));

    public async Task<VisionOcrResult> ReadAsync(OcrDocumentKind kind, byte[] jpeg, CancellationToken ct = default)
    {
        var r = await primary.ReadAsync(kind, jpeg, ct);
        if (fallback is null) return r;

        var primaryDown = IsUnavailable(r);
        var lowConfidence = fallbackOnLowConfidence && r.Success
            && r.Confidence is { } c && c < fallbackConfidenceThreshold;
        if (!primaryDown && !lowConfidence) return r;

        logger.LogInformation("Primary server OCR {Reason}; using the fallback model for {Kind}.",
            primaryDown ? "unavailable" : "low confidence", kind);
        var f = await fallback.ReadAsync(kind, jpeg, ct);
        if (f.Success) return f;
        // Neither succeeded: keep a real read over an outage, and the primary result otherwise.
        return r.Success ? r : (primaryDown && !IsUnavailable(f) ? f : r);
    }

    /// <summary>An outage (disabled / HTTP / timeout / transport refused) — not a successful "nothing legible" read.</summary>
    public static bool IsUnavailable(VisionOcrResult r)
        => !r.Success && r.Error is not null && !r.Error.StartsWith("Model returned no JSON", StringComparison.Ordinal);
}
