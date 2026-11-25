using Orient.Domain;

namespace Orient.Application.Security;

/// <summary>A real location fix (never fabricated) as stored for a GPS batch.</summary>
public sealed record LocationSample(
    Guid Id,
    DateTime FixTimeUtc,
    double Latitude,
    double Longitude,
    double? AccuracyMeters,
    bool IsMock = false);

/// <summary>Thresholds for <see cref="LocationIntegrityAnalyzer"/> (mapped from AppSettings by the caller).</summary>
public sealed record LocationIntegrityOptions
{
    /// <summary>GPSJumpSpeedThresholdKmh.</summary>
    public double JumpSpeedThresholdKmh { get; init; } = 180;
    /// <summary>LocationAccuracyThreshold: accuracy worse than this (or unknown) counts as "poor".</summary>
    public double PoorAccuracyMeters { get; init; } = 100;
    /// <summary>Minimum distance for a move to be considered a jump at all (filters GPS jitter).</summary>
    public double MinJumpDistanceMeters { get; init; } = 1000;
    /// <summary>Consecutive identical coordinates (with non-zero accuracy and distinct times) to flag a repeated fix.</summary>
    public int RepeatedIdenticalMinCount { get; init; } = 5;
    /// <summary>Fix times later than server time + this are "in the future".</summary>
    public TimeSpan FutureTolerance { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>A fix older than its predecessor by more than this is "out of order".</summary>
    public TimeSpan OutOfOrderTolerance { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>DetectMockLocation; when false the mock flag is ignored.</summary>
    public bool DetectMockLocation { get; init; } = true;
}

/// <summary>One finding for one sample (reason code = Orient.Domain.GpsIntegrityEventTypes value).</summary>
public sealed record LocationIntegrityFinding(Guid SampleId, string ReasonCode, string Detail);

public sealed record LocationIntegrityResult
{
    public LocationIntegrityRisk Risk { get; init; } = LocationIntegrityRisk.Normal;
    /// <summary>Distinct reason codes, in a stable order.</summary>
    public IReadOnlyList<string> ReasonCodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<LocationIntegrityFinding> Findings { get; init; } = Array.Empty<LocationIntegrityFinding>();

    /// <summary>Comma-separated reason codes truncated to 200 chars (AppGPSIntegrityEvent.ReasonCodes).</summary>
    public string ReasonCodesText
    {
        get
        {
            var s = string.Join(",", ReasonCodes);
            return s.Length <= 200 ? s : s[..200];
        }
    }

    public bool RaisesAlert => Risk >= LocationIntegrityRisk.Suspicious;
}

/// <summary>
/// Server-side location integrity checks for a GPS batch (design §3). Pure. Signals are risk indicators only, never
/// proof: a single mock-location flag yields at most <see cref="LocationIntegrityRisk.Suspicious"/>; higher levels need
/// independent corroborating signals.
/// </summary>
public static class LocationIntegrityAnalyzer
{
    private static readonly string[] Order =
    {
        GpsIntegrityEventTypes.MockLocationFlag, GpsIntegrityEventTypes.ImpossibleSpeed, GpsIntegrityEventTypes.SuspiciousJump,
        GpsIntegrityEventTypes.RepeatedIdenticalFix, GpsIntegrityEventTypes.TimestampInconsistent
    };

    /// <param name="samples">Fixes in device capture order (as received).</param>
    /// <param name="previous">Last stored fix before this batch (optional) for continuity checks.</param>
    /// <param name="serverNowUtc">Server receive time.</param>
    public static LocationIntegrityResult Analyze(
        IReadOnlyList<LocationSample> samples, LocationSample? previous, DateTime serverNowUtc, LocationIntegrityOptions? options = null)
    {
        var o = options ?? new LocationIntegrityOptions();
        var findings = new List<LocationIntegrityFinding>();
        if (samples.Count == 0) return new LocationIntegrityResult();

        // 1. Mock flag (device-reported)
        if (o.DetectMockLocation)
            foreach (var s in samples.Where(s => s.IsMock))
                findings.Add(new(s.Id, GpsIntegrityEventTypes.MockLocationFlag, "Device reported the fix as coming from a mock provider."));

        // 2. Future timestamps
        foreach (var s in samples.Where(s => s.FixTimeUtc > serverNowUtc + o.FutureTolerance))
            findings.Add(new(s.Id, GpsIntegrityEventTypes.TimestampInconsistent,
                $"Fix time {s.FixTimeUtc:u} is later than server time {serverNowUtc:u}."));

        // 3. Pairwise: out-of-order, implied speed, jumps
        var chain = new List<LocationSample>();
        if (previous is not null) chain.Add(previous);
        chain.AddRange(samples);
        for (var i = 1; i < chain.Count; i++)
        {
            var a = chain[i - 1];
            var b = chain[i];
            var dt = (b.FixTimeUtc - a.FixTimeUtc).TotalSeconds;
            var dist = GeoMath.DistanceMeters(a.Latitude, a.Longitude, b.Latitude, b.Longitude);

            if (b.FixTimeUtc < a.FixTimeUtc - o.OutOfOrderTolerance)
            {
                findings.Add(new(b.Id, GpsIntegrityEventTypes.TimestampInconsistent,
                    $"Fix time {b.FixTimeUtc:u} is earlier than the preceding fix {a.FixTimeUtc:u}."));
                continue;
            }
            if (dist < o.MinJumpDistanceMeters) continue;

            if (dt <= 0)
            {
                findings.Add(new(b.Id, GpsIntegrityEventTypes.TimestampInconsistent,
                    $"Two fixes {dist:0} m apart carry the same time."));
                continue;
            }

            var rawKmh = dist / dt * 3.6;
            if (rawKmh <= o.JumpSpeedThresholdKmh) continue;

            // Accuracy-adjusted: subtract both uncertainty radii. Unknown accuracy counts as poor.
            var accA = a.AccuracyMeters ?? o.PoorAccuracyMeters;
            var accB = b.AccuracyMeters ?? o.PoorAccuracyMeters;
            var adjusted = Math.Max(0, dist - Math.Max(0, accA) - Math.Max(0, accB));
            var adjustedKmh = adjusted / dt * 3.6;
            var poor = a.AccuracyMeters is null || b.AccuracyMeters is null
                       || a.AccuracyMeters > o.PoorAccuracyMeters || b.AccuracyMeters > o.PoorAccuracyMeters;

            if (!poor && adjustedKmh > o.JumpSpeedThresholdKmh)
                findings.Add(new(b.Id, GpsIntegrityEventTypes.ImpossibleSpeed,
                    $"Implied speed {adjustedKmh:0} km/h over {adjusted:0} m in {dt:0} s exceeds {o.JumpSpeedThresholdKmh:0} km/h."));
            else
                findings.Add(new(b.Id, GpsIntegrityEventTypes.SuspiciousJump,
                    $"Jump of {dist:0} m in {dt:0} s ({rawKmh:0} km/h) with accuracy {Fmt(a.AccuracyMeters)}/{Fmt(b.AccuracyMeters)} m."));
        }

        // 4. Repeated identical fixes (exact same coordinates, non-zero accuracy, distinct times)
        var run = 1;
        for (var i = 1; i <= samples.Count; i++)
        {
            var same = i < samples.Count && IsIdentical(samples[i - 1], samples[i]);
            if (same) { run++; continue; }
            if (run >= Math.Max(2, o.RepeatedIdenticalMinCount))
                findings.Add(new(samples[i - 1].Id, GpsIntegrityEventTypes.RepeatedIdenticalFix,
                    $"{run} consecutive fixes reported identical coordinates."));
            run = 1;
        }

        var codes = Order.Where(c => findings.Any(f => f.ReasonCode == c)).ToList();
        return new LocationIntegrityResult { Risk = Combine(codes), ReasonCodes = codes, Findings = findings };
    }

    /// <summary>
    /// Combines distinct signal kinds into a risk level.
    /// <list type="bullet">
    /// <item>none ⇒ Normal; one weak signal (jump with poor accuracy, repeated fix, timestamp) ⇒ Uncertain;</item>
    /// <item>mock flag alone or impossible speed alone ⇒ Suspicious (never more on its own); two weak signals ⇒ Suspicious;</item>
    /// <item>a strong signal (mock / impossible speed) plus any other independent signal ⇒ HighRisk;</item>
    /// <item>three or more independent signals including a strong one ⇒ RequiresManualReview.</item>
    /// </list>
    /// </summary>
    public static LocationIntegrityRisk Combine(IReadOnlyCollection<string> distinctCodes)
    {
        var strong = distinctCodes.Count(c => c is GpsIntegrityEventTypes.MockLocationFlag or GpsIntegrityEventTypes.ImpossibleSpeed);
        var weak = distinctCodes.Count - strong;
        var total = strong + weak;
        if (total == 0) return LocationIntegrityRisk.Normal;
        if (strong == 0) return weak >= 2 ? LocationIntegrityRisk.Suspicious : LocationIntegrityRisk.Uncertain;
        if (total == 1) return LocationIntegrityRisk.Suspicious;
        if (total == 2) return LocationIntegrityRisk.HighRisk;
        return LocationIntegrityRisk.RequiresManualReview;
    }

    private static bool IsIdentical(LocationSample a, LocationSample b) =>
        a.Latitude == b.Latitude && a.Longitude == b.Longitude
        && a.FixTimeUtc != b.FixTimeUtc
        && a.AccuracyMeters is > 0 && b.AccuracyMeters is > 0;

    private static string Fmt(double? acc) => acc is null ? "unknown" : acc.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
}
