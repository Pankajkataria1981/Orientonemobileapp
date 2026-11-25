using Orient.Domain;

namespace Orient.Application.Rules;

/// <summary>Result of one verification rule. A failed rule is a FLAG for human review, never proof of fraud.</summary>
public sealed record RuleResult(string RuleCode, bool Passed, int Score, string Explanation)
{
    public static RuleResult Pass(string code, string explanation) => new(code, true, 0, explanation);
    public static RuleResult Flag(string code, int score, string explanation) => new(code, false, score, explanation);
}

public sealed record RiskThresholds(int Low = 20, int Medium = 40, int High = 60, int ManualReview = 80);

public static class RiskScoring
{
    public static int Total(IEnumerable<RuleResult> results) => Math.Min(100, results.Where(r => !r.Passed).Sum(r => r.Score));

    public static RiskLevel ToLevel(int score, RiskThresholds? t = null)
    {
        t ??= new RiskThresholds();
        if (score >= t.ManualReview) return RiskLevel.RequiresManualReview;
        if (score >= t.High) return RiskLevel.High;
        if (score >= t.Medium) return RiskLevel.Medium;
        if (score >= t.Low) return RiskLevel.Low;
        return RiskLevel.None;
    }

    /// <summary>Any failed rule ⇒ Flagged (needs review); otherwise Verified.</summary>
    public static VerificationStatus ToStatus(IEnumerable<RuleResult> results) =>
        results.Any(r => !r.Passed) ? VerificationStatus.Flagged : VerificationStatus.Verified;
}

/// <summary>Stable rule codes (persisted in AppVerificationResult / AppFuelFraudAlert).</summary>
public static class RuleCodes
{
    // Common
    public const string GpsMissing = "GPS_MISSING";
    public const string GpsAccuracy = "GPS_ACCURACY";
    public const string MockLocation = "MOCK_LOCATION";
    public const string DeviceIntegrity = "DEVICE_INTEGRITY";
    public const string ClockSkew = "CLOCK_SKEW";
    public const string SelfieMissing = "SELFIE_MISSING";
    public const string SelfieFaceCount = "SELFIE_FACE_COUNT";
    public const string SelfieLiveness = "SELFIE_LIVENESS";
    public const string ImageReuse = "IMAGE_REUSE";
    public const string ImageNearDuplicate = "IMAGE_NEAR_DUPLICATE";
    public const string FaceMismatch = "FACE_MISMATCH";

    // Attendance
    public const string Geofence = "GEOFENCE";
    public const string DuplicateAttendance = "DUPLICATE_ATTENDANCE";

    // Visit
    public const string VisitLocationMismatch = "VISIT_LOCATION_MISMATCH";
    public const string VisitShortDuration = "VISIT_SHORT_DURATION";
    public const string VisitMissingCheckout = "VISIT_MISSING_CHECKOUT";
    public const string VisitOverlap = "VISIT_OVERLAP";
    public const string VisitDuplicate = "VISIT_DUPLICATE";
    public const string VisitUnusualLocation = "VISIT_UNUSUAL_LOCATION";

    // Fuel
    public const string OdometerRollback = "ODOMETER_ROLLBACK";
    public const string UnrealisticDistance = "UNREALISTIC_DISTANCE";
    public const string RefuelFrequency = "REFUEL_FREQUENCY";
    public const string QuantityAboveCapacity = "QUANTITY_ABOVE_CAPACITY";
    public const string AbnormalQuantity = "ABNORMAL_QUANTITY";
    public const string RateAmountMismatch = "RATE_AMOUNT_MISMATCH";
    public const string EfficiencyDeviation = "EFFICIENCY_DEVIATION";
    public const string DuplicateReceipt = "DUPLICATE_RECEIPT";
    public const string IdenticalPumpScreen = "IDENTICAL_PUMP_SCREEN";
    public const string StationLocationMismatch = "STATION_LOCATION_MISMATCH";
    public const string FuelTypeMismatch = "FUEL_TYPE_MISMATCH";
    public const string UnauthorizedVehicle = "UNAUTHORIZED_VEHICLE";
    public const string UnknownVehicle = "UNKNOWN_VEHICLE";
    public const string OcrDisagreement = "OCR_DISAGREEMENT";
    public const string ManualCorrection = "MANUAL_CORRECTION";
    public const string ReceiptMissing = "RECEIPT_MISSING";
}
