using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Core;

/// <summary>Builds the Contracts <see cref="OcrValue"/> from what OCR read and what the employee finally submitted.</summary>
public static class OcrValueBuilder
{
    /// <param name="detectedText">Raw OCR text (null if OCR not available or nothing detected).</param>
    /// <param name="detectedValue">Parsed/normalised OCR value used for comparison (null if none).</param>
    /// <param name="finalValue">Value the employee submits.</param>
    /// <param name="detectedSource">Where the OCR pre-fill came from (Device = on-device ML Kit, Server = server vision
    /// model). Ignored when nothing was detected (the value is then Manual).</param>
    public static OcrValue Build(string? detectedText, string? detectedValue, double? confidence, string finalValue, string? correctionReason,
        OcrSource detectedSource = OcrSource.Device)
    {
        var final = (finalValue ?? "").Trim();
        var hadOcr = !string.IsNullOrWhiteSpace(detectedValue);
        var corrected = hadOcr && !string.Equals(Canon(detectedValue), Canon(final), StringComparison.Ordinal);
        return new OcrValue
        {
            DetectedText = detectedText,
            Confidence = confidence,
            FinalValue = final,
            WasCorrected = corrected,
            CorrectionReason = corrected ? correctionReason?.Trim() : null,
            Source = hadOcr ? detectedSource : OcrSource.Manual
        };
    }

    /// <summary>
    /// Whether an OCR reading is confident enough to pre-fill into the field. A KNOWN confidence below the
    /// <c>MinimumOCRConfidence</c> setting means "show it as a hint but make the employee enter the value" — the
    /// setting's documented contract ("values below this confidence must be confirmed"). Prevents a low-confidence
    /// misread (e.g. a dropped odometer digit, or a receipt label read as a number) from being accepted untouched.
    /// Unknown confidence (null) keeps the previous behaviour of pre-filling.
    /// </summary>
    public static bool ShouldPrefill(double? confidence, double? minConfidence)
        => !(confidence is double c && minConfidence is double min && min > 0 && c < min);

    /// <summary>
    /// True when the employee entered a value that DIFFERS from the OCR value and a reason is required but missing.
    /// An empty final value is "not entered yet" (handled by field validation), NOT a change — so it never needs a reason.
    /// </summary>
    public static bool NeedsReason(string? detectedValue, string finalValue, string? reason, bool requireReason) =>
        requireReason && !string.IsNullOrWhiteSpace(detectedValue) && !string.IsNullOrWhiteSpace(finalValue)
        && !string.Equals(Canon(detectedValue), Canon(finalValue), StringComparison.Ordinal)
        && string.IsNullOrWhiteSpace(reason);

    private static string Canon(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant().TrimStart('0');
}
