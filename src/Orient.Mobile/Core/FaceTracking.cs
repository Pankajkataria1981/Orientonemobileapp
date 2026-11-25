namespace Orient.Mobile.Core;

/// <summary>
/// One face-detection observation on a captured frame. Coordinates are normalised to [0,1] of the frame.
/// <para><see cref="YawDegrees"/>, <see cref="LeftEyeOpen"/> and <see cref="RightEyeOpen"/> are populated only by the
/// richer ML Kit detector; they are null when only the basic android.media.FaceDetector is available, and the liveness
/// engine then falls back to the centre/size heuristic.</para>
/// </summary>
public sealed record FaceObservation(
    DateTime TimestampUtc, int FaceCount, double CenterX, double CenterY, double EyeDistance, double Confidence,
    double? YawDegrees = null, double? LeftEyeOpen = null, double? RightEyeOpen = null);

/// <summary>
/// Auto-capture logic for the fuel selfie (step 5): capture when exactly one face has been stable for
/// <see cref="StableDuration"/>. Manual capture is offered only after <see cref="ManualFallbackAfter"/>.
/// Pure state machine, driven by observations from the platform face detector.
/// </summary>
public sealed class FaceStabilityTracker
{
    public TimeSpan StableDuration { get; }
    public TimeSpan ManualFallbackAfter { get; }
    /// <summary>Max centre movement (fraction of frame) between frames still considered "stable".</summary>
    public double MaxMovement { get; }

    private readonly DateTime _startedUtc;
    private FaceObservation? _stableSince;
    private FaceObservation? _last;

    public FaceStabilityTracker(DateTime startedUtc, TimeSpan? stableDuration = null, TimeSpan? manualFallbackAfter = null, double maxMovement = 0.08)
    {
        _startedUtc = startedUtc;
        StableDuration = stableDuration ?? TimeSpan.FromSeconds(1.5);
        ManualFallbackAfter = manualFallbackAfter ?? TimeSpan.FromSeconds(20);
        MaxMovement = maxMovement;
    }

    public FaceObservation? LastObservation => _last;

    /// <summary>Feed an observation. Returns true when the auto-capture condition is met.</summary>
    public bool Observe(FaceObservation obs)
    {
        if (obs.FaceCount != 1)
        {
            _stableSince = null;
            _last = obs;
            return false;
        }
        if (_last is { FaceCount: 1 } prev && _stableSince != null)
        {
            var moved = Math.Sqrt(Math.Pow(obs.CenterX - prev.CenterX, 2) + Math.Pow(obs.CenterY - prev.CenterY, 2));
            if (moved > MaxMovement) _stableSince = obs;
        }
        else
        {
            _stableSince = obs;
        }
        _last = obs;
        return obs.TimestampUtc - _stableSince.TimestampUtc >= StableDuration;
    }

    /// <summary>Remaining seconds until auto-capture (for countdown text), or null when no stable face.</summary>
    public double? SecondsRemaining(DateTime nowUtc)
    {
        if (_stableSince == null || _last is not { FaceCount: 1 }) return null;
        var remaining = StableDuration - (nowUtc - _stableSince.TimestampUtc);
        return Math.Max(0, remaining.TotalSeconds);
    }

    public bool ManualFallbackAllowed(DateTime nowUtc) => nowUtc - _startedUtc >= ManualFallbackAfter;
}

/// <summary>Which active-liveness challenge the employee must perform. Server setting <c>LivenessMode</c>.</summary>
public enum LivenessMode
{
    /// <summary>Turn the head (or move closer). Works with any detector via the centre/size heuristic.</summary>
    HeadTurn,
    /// <summary>Blink. Needs the ML Kit detector (eye-open probability); falls back to <see cref="HeadTurn"/> if unavailable.</summary>
    Blink,
    /// <summary>Either a head turn or a blink passes (most forgiving).</summary>
    Any
}

public static class LivenessModeParser
{
    public static LivenessMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "blink" => LivenessMode.Blink,
        "any" or "either" => LivenessMode.Any,
        _ => LivenessMode.HeadTurn,
    };
}

/// <summary>
/// Active-liveness challenge, fed a stream of <see cref="FaceObservation"/> over a few seconds (NOT a single
/// before/after snapshot — that was the cause of "movement not detected even after moving"). It passes as soon as the
/// required motion is seen relative to the first stable frame:
/// <list type="bullet">
/// <item><b>Head turn:</b> the ML Kit yaw angle moves past a threshold, or (no yaw data) the face centre shifts / the
/// face size changes, confirmed over two frames to reject detector noise.</item>
/// <item><b>Blink:</b> both eyes go from open to closed and back to open (needs ML Kit eye-open probability).</item>
/// </list>
/// LIMITATION: this is a risk signal for the server, not proof of liveness — it defeats a static held photo but not a
/// replayed video. Nothing here is a hard gate; the server records the outcome and weighs it.
/// </summary>
public sealed class LivenessChallenge
{
    public const double YawTurnDegrees = 16;        // ML Kit: head-yaw change from baseline
    public const double EyeOpenHigh = 0.60;         // both eyes considered open
    public const double EyeOpenLow = 0.35;          // both eyes considered closed
    public const double MinCenterShift = 0.06;      // heuristic: 6% of frame
    public const double MinSizeChangeRatio = 0.14;  // heuristic: 14% eye-distance change

    private readonly LivenessMode _mode;
    private FaceObservation? _baseline;
    private int _headHits;        // consecutive heuristic over-threshold frames (noise rejection)
    private bool _eyesClosedSeen; // blink: have we observed a closed-eye frame since the last open frame

    public LivenessChallenge(LivenessMode mode) => _mode = mode;

    /// <summary>True once the challenge has been satisfied.</summary>
    public bool Passed { get; private set; }

    /// <summary>True once any observation carried eye-open data (ML Kit). Blink cannot run until this is true.</summary>
    public bool BlinkSupported { get; private set; }

    /// <summary>True once a face has been seen and a baseline captured.</summary>
    public bool HasFace => _baseline != null;

    /// <summary>Feed one observation. Returns <see cref="Passed"/>.</summary>
    public bool Observe(FaceObservation o)
    {
        if (Passed) return true;
        if (o.LeftEyeOpen.HasValue && o.RightEyeOpen.HasValue) BlinkSupported = true;
        if (o.FaceCount != 1)
        {
            _headHits = 0;            // lost the single face: don't accumulate movement across a gap
            return false;
        }
        _baseline ??= o;

        var head = _mode is LivenessMode.HeadTurn or LivenessMode.Any && CheckHeadTurn(o);
        var blink = _mode is LivenessMode.Blink or LivenessMode.Any && CheckBlink(o);
        if (head || blink) Passed = true;
        return Passed;
    }

    private bool CheckHeadTurn(FaceObservation o)
    {
        if (_baseline is null) return false;
        // Preferred: real yaw angle from ML Kit — a turn in place is detected directly.
        if (o.YawDegrees is double yaw && _baseline.YawDegrees is double baseYaw)
        {
            if (Math.Abs(yaw - baseYaw) >= YawTurnDegrees) return true;
            // keep falling through to the heuristic too, in case yaw is noisy
        }
        var shift = Math.Sqrt(Math.Pow(o.CenterX - _baseline.CenterX, 2) + Math.Pow(o.CenterY - _baseline.CenterY, 2));
        var sizeChange = _baseline.EyeDistance > 0 ? Math.Abs(o.EyeDistance - _baseline.EyeDistance) / _baseline.EyeDistance : 0;
        if (shift >= MinCenterShift || sizeChange >= MinSizeChangeRatio)
        {
            _headHits++;
            return _headHits >= 2; // require two consecutive frames so detector jitter alone can't pass it
        }
        _headHits = 0;
        return false;
    }

    private bool CheckBlink(FaceObservation o)
    {
        if (o.LeftEyeOpen is not double l || o.RightEyeOpen is not double r) return false;
        var open = (l + r) / 2.0;
        if (open <= EyeOpenLow) { _eyesClosedSeen = true; return false; }
        if (open >= EyeOpenHigh && _eyesClosedSeen) return true; // closed → open transition = one blink
        return false;
    }
}
