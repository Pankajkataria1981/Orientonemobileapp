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

public sealed record CaptureRequest(CaptureMode Mode, EvidenceKind Kind, string TitleKey, string? InstructionKey = null, bool RequireLiveness = false);

/// <summary>An in-app camera capture that passed the on-device checks (or was accepted after manual fallback).</summary>
public sealed record CaptureResult(
    byte[] Jpeg,
    EvidenceKind Kind,
    DateTime CapturedUtc,
    ImageQuality Quality,
    int? FacesDetected,
    bool? LivenessPassed,
    bool ManualCapture);
