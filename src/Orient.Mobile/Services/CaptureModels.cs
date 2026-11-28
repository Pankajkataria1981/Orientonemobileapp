using Orient.Domain;
using Orient.Mobile.Core;

namespace Orient.Mobile.Services;

public enum CaptureMode
{
    /// <summary>Front camera, shutter button, exactly one face required (when face verification enabled).</summary>
    Selfie,
    /// <summary>Front camera, NO shutter button: auto-captures once one face is stable for ~1.5 s (fuel step 5).</summary>
    AutoSelfie,
    /// <summary>Back camera, shutter button, sharpness/brightness checks (plates, odometers, pump displays, receipts, site photos).</summary>
    Document
}

public sealed record CaptureRequest(CaptureMode Mode, EvidenceKind Kind, string TitleKey, string? InstructionKey = null, bool RequireLiveness = false, CaptureRoi? Roi = null);

/// <summary>
/// A centered region of interest, as fractions (0..1) of the captured frame. Used for two things at once:
/// it draws the on-screen framing box the employee aims through, and it crops the image sent to OCR so the
/// engine reads only the subject (e.g. one dispenser display, not the twin next to it). The <b>full</b> frame is
/// always what gets stored as evidence — the crop never leaves the device as a separate image.
/// Because the preview is centre-cropped to fill, a box drawn at a given fraction maps to a region of the full
/// frame that is at least that large, so a subject centred in the box is always inside the crop.
/// </summary>
public sealed record CaptureRoi(double WidthFraction, double HeightFraction)
{
    public static readonly CaptureRoi Plate = new(0.92, 0.42);
    public static readonly CaptureRoi Odometer = new(0.90, 0.46);
    public static readonly CaptureRoi PumpDisplay = new(0.72, 0.60);
}

/// <summary>An in-app camera capture that passed the on-device checks (or was accepted after manual fallback).</summary>
public sealed record CaptureResult(
    byte[] Jpeg,
    EvidenceKind Kind,
    DateTime CapturedUtc,
    ImageQuality Quality,
    int? FacesDetected,
    bool? LivenessPassed,
    bool ManualCapture)
{
    private readonly byte[]? _ocrJpeg;

    /// <summary>The image fed to OCR: the ROI crop when one was requested, otherwise the full <see cref="Jpeg"/>.
    /// Never stored or uploaded — evidence is always the full frame.</summary>
    public byte[] OcrJpeg
    {
        get => _ocrJpeg ?? Jpeg;
        init => _ocrJpeg = value;
    }
}
