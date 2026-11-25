using Orient.Contracts;
using Orient.Domain;

namespace Orient.Application.Rules;

/// <summary>Shared evidence/location/device rules used by attendance, visit and fuel verification.</summary>
public static class CommonRules
{
    public static RuleResult Location(GeoFix? fix, double minAccuracyMeters, bool required = true)
    {
        if (fix is null || !GeoMath.IsValidCoordinate(fix.Latitude, fix.Longitude))
            return required
                ? RuleResult.Flag(RuleCodes.GpsMissing, 25, "No valid GPS fix was captured with this record.")
                : RuleResult.Pass(RuleCodes.GpsMissing, "GPS not required.");
        if (fix.AccuracyMeters is null)
            return RuleResult.Flag(RuleCodes.GpsAccuracy, 10, "GPS accuracy was not reported by the device.");
        if (fix.AccuracyMeters > minAccuracyMeters)
            return RuleResult.Flag(RuleCodes.GpsAccuracy, fix.AccuracyMeters > minAccuracyMeters * 4 ? 20 : 10,
                $"GPS accuracy {fix.AccuracyMeters:0} m is worse than the required {minAccuracyMeters:0} m.");
        return RuleResult.Pass(RuleCodes.GpsAccuracy, $"GPS accuracy {fix.AccuracyMeters:0} m.");
    }

    public static RuleResult Mock(GeoFix? fix, DeviceSignals signals)
    {
        if (fix?.IsMock == true)
            return RuleResult.Flag(RuleCodes.MockLocation, 60, "The location provider marked this fix as a mock (simulated) location.");
        if (signals.MockLocationAppDetected)
            return RuleResult.Flag(RuleCodes.MockLocation, 30, "A mock-location app was detected on the device (fix itself not marked mock).");
        return RuleResult.Pass(RuleCodes.MockLocation, "No mock-location signal.");
    }

    public static RuleResult Device(DeviceSignals s)
    {
        var reasons = new List<string>();
        var score = 0;
        if (s.RootIndicators) { reasons.Add("root indicators"); score += 20; }
        if (s.IsEmulator) { reasons.Add("emulator"); score += 40; }
        if (!s.AutoTimeEnabled) { reasons.Add("automatic time disabled"); score += 10; }
        if (s.DeveloperOptionsEnabled) { reasons.Add("developer options enabled"); score += 5; }
        return reasons.Count == 0
            ? RuleResult.Pass(RuleCodes.DeviceIntegrity, "No device integrity signals.")
            : RuleResult.Flag(RuleCodes.DeviceIntegrity, Math.Min(score, 50), "Device signals: " + string.Join(", ", reasons) + ".");
    }

    /// <summary>
    /// Compares device capture time against GNSS fix time (hard to fake) and against the server time of receipt
    /// for online submissions. Offline submissions legitimately arrive late, so only future times are suspicious.
    /// </summary>
    public static RuleResult Clock(DateTime deviceCaptureUtc, GeoFix? fix, DateTime serverReceivedUtc, bool capturedOffline, int toleranceMinutes = 10)
    {
        if (deviceCaptureUtc > serverReceivedUtc.AddMinutes(toleranceMinutes))
            return RuleResult.Flag(RuleCodes.ClockSkew, 30, $"Device time is {(deviceCaptureUtc - serverReceivedUtc).TotalMinutes:0} min in the future compared with the server.");
        if (fix is not null && Math.Abs((deviceCaptureUtc - fix.FixTimeUtc).TotalMinutes) > toleranceMinutes)
            return RuleResult.Flag(RuleCodes.ClockSkew, 20, $"Device clock differs from GPS fix time by {Math.Abs((deviceCaptureUtc - fix.FixTimeUtc).TotalMinutes):0} min.");
        if (!capturedOffline && (serverReceivedUtc - deviceCaptureUtc).TotalMinutes > 60 * 24)
            return RuleResult.Flag(RuleCodes.ClockSkew, 10, "Record marked online but captured more than 24 h before receipt.");
        return RuleResult.Pass(RuleCodes.ClockSkew, "Device time consistent.");
    }

    public static RuleResult Selfie(EvidenceRef? selfie, bool required, bool livenessRequired)
    {
        if (selfie is null)
            return required ? RuleResult.Flag(RuleCodes.SelfieMissing, 40, "Required selfie is missing.") : RuleResult.Pass(RuleCodes.SelfieMissing, "Selfie not required.");
        if (selfie.FacesDetected is not null && selfie.FacesDetected != 1)
            return RuleResult.Flag(RuleCodes.SelfieFaceCount, 30, $"Selfie shows {selfie.FacesDetected} faces (exactly one expected).");
        if (livenessRequired && selfie.LivenessPassed == false)
            return RuleResult.Flag(RuleCodes.SelfieLiveness, 25, "On-device liveness check did not pass.");
        return RuleResult.Pass(RuleCodes.SelfieFaceCount, "Selfie present with one face.");
    }

    /// <param name="exactDuplicates">Other evidence rows (different owner) with identical SHA-256.</param>
    /// <param name="nearDuplicates">Other evidence rows with perceptual-hash Hamming distance under threshold.</param>
    public static RuleResult ImageReuse(string kindLabel, int exactDuplicates, int nearDuplicates)
    {
        if (exactDuplicates > 0)
            return RuleResult.Flag(RuleCodes.ImageReuse, 60, $"{kindLabel} photo is byte-identical to {exactDuplicates} earlier submission(s).");
        if (nearDuplicates > 0)
            return RuleResult.Flag(RuleCodes.ImageNearDuplicate, 30, $"{kindLabel} photo is visually near-identical to {nearDuplicates} earlier submission(s).");
        return RuleResult.Pass(RuleCodes.ImageReuse, $"{kindLabel} photo is unique.");
    }
}
