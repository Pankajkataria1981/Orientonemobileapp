using Orient.Contracts;
using Orient.Domain;

namespace Orient.Application.Rules;

public sealed record GeofenceTarget(string Name, double Latitude, double Longitude, int RadiusMeters);

public sealed record AttendanceCheckContext
{
    public required AttendanceSubmitRequest Request { get; init; }
    public required DateTime ServerReceivedUtc { get; init; }
    public GeofenceTarget? Target { get; init; }
    public double MinAccuracyMeters { get; init; } = 50;
    public bool RequireSelfie { get; init; } = true;
    public bool RequireLiveness { get; init; }
    /// <summary>Other attendance rows of the same type for this employee on the same local date.</summary>
    public int SameDaySameTypeCount { get; init; }
    public int SelfieExactDuplicates { get; init; }
    public int SelfieNearDuplicates { get; init; }
}

public static class AttendanceRules
{
    /// <summary>Categories where the employee must be inside a configured geofence.</summary>
    public static bool RequiresGeofence(AttendanceCategory c) =>
        c is AttendanceCategory.Office or AttendanceCategory.ReportingPlace or AttendanceCategory.Site;

    public static (IReadOnlyList<RuleResult> Results, double? DistanceMeters, bool? Inside) Evaluate(AttendanceCheckContext ctx)
    {
        var r = ctx.Request;
        var results = new List<RuleResult>
        {
            CommonRules.Location(r.Location, ctx.MinAccuracyMeters),
            CommonRules.Mock(r.Location, r.Signals),
            CommonRules.Device(r.Signals),
            CommonRules.Clock(r.DeviceCaptureTimeUtc, r.Location, ctx.ServerReceivedUtc, r.CapturedOffline),
            CommonRules.Selfie(r.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.AttendanceSelfie), ctx.RequireSelfie, ctx.RequireLiveness),
            CommonRules.ImageReuse("Attendance selfie", ctx.SelfieExactDuplicates, ctx.SelfieNearDuplicates)
        };

        double? distance = null;
        bool? inside = null;
        if (RequiresGeofence(r.Category))
        {
            if (ctx.Target is null)
                results.Add(RuleResult.Flag(RuleCodes.Geofence, 20, "No reporting location is configured for this attendance category."));
            else if (r.Location is not null)
            {
                distance = GeoMath.DistanceMeters(r.Location.Latitude, r.Location.Longitude, ctx.Target.Latitude, ctx.Target.Longitude);
                // Allow the reported accuracy as tolerance, capped so a poor fix cannot "stretch" the fence indefinitely.
                var tolerance = Math.Min(r.Location.AccuracyMeters ?? 0, ctx.Target.RadiusMeters);
                inside = distance <= ctx.Target.RadiusMeters + tolerance;
                results.Add(inside.Value
                    ? RuleResult.Pass(RuleCodes.Geofence, $"Inside {ctx.Target.Name} ({distance:0} m from centre, radius {ctx.Target.RadiusMeters} m).")
                    : RuleResult.Flag(RuleCodes.Geofence, distance > ctx.Target.RadiusMeters * 5 ? 40 : 25,
                        $"Outside {ctx.Target.Name}: {distance:0} m from centre, allowed radius {ctx.Target.RadiusMeters} m."));
            }
        }

        results.Add(ctx.SameDaySameTypeCount > 0
            ? RuleResult.Flag(RuleCodes.DuplicateAttendance, 15, $"{ctx.SameDaySameTypeCount} other {r.AttendanceType} record(s) already exist for this date.")
            : RuleResult.Pass(RuleCodes.DuplicateAttendance, "First record of this type today."));

        return (results, distance, inside);
    }
}

public sealed record VisitCheckContext
{
    public required DateTime ServerReceivedUtc { get; init; }
    public DateTime? CheckInUtc { get; init; }
    public DateTime? CheckOutUtc { get; init; }
    public GeoFix? CheckInFix { get; init; }
    public GeoFix? CheckOutFix { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public bool CapturedOffline { get; init; }
    /// <summary>Expected coordinates: planned/party location when known.</summary>
    public double? ExpectedLatitude { get; init; }
    public double? ExpectedLongitude { get; init; }
    public double LocationToleranceMeters { get; init; } = 300;
    public double MinAccuracyMeters { get; init; } = 50;
    public int MinDurationMinutes { get; init; } = 5;
    public int MaxOpenHours { get; init; } = 10;
    public bool RequireSelfie { get; init; } = true;
    public bool RequireLiveness { get; init; }
    public EvidenceRef? CheckInSelfie { get; init; }
    public int SelfieExactDuplicates { get; init; }
    public int SelfieNearDuplicates { get; init; }
    /// <summary>Other visits of this employee whose [check-in, check-out] overlaps this visit.</summary>
    public int OverlappingVisits { get; init; }
    /// <summary>Other visits by this employee to the same party on the same local date.</summary>
    public int SamePartySameDay { get; init; }
    /// <summary>Distance in metres to the closest previous check-in at this party (null when no history).</summary>
    public double? DistanceFromPartyHistoryMeters { get; init; }
}

public static class VisitRules
{
    public static IReadOnlyList<RuleResult> Evaluate(VisitCheckContext c)
    {
        var results = new List<RuleResult>
        {
            CommonRules.Location(c.CheckInFix, c.MinAccuracyMeters),
            CommonRules.Mock(c.CheckInFix, c.Signals),
            CommonRules.Device(c.Signals),
            CommonRules.Selfie(c.CheckInSelfie, c.RequireSelfie, c.RequireLiveness),
            CommonRules.ImageReuse("Visit selfie", c.SelfieExactDuplicates, c.SelfieNearDuplicates)
        };
        if (c.CheckInUtc is { } ci)
            results.Add(CommonRules.Clock(ci, c.CheckInFix, c.ServerReceivedUtc, c.CapturedOffline));

        if (c.CheckInFix is not null && c.ExpectedLatitude is { } elat && c.ExpectedLongitude is { } elon)
        {
            var d = GeoMath.DistanceMeters(c.CheckInFix.Latitude, c.CheckInFix.Longitude, elat, elon);
            results.Add(d <= c.LocationToleranceMeters + Math.Min(c.CheckInFix.AccuracyMeters ?? 0, c.LocationToleranceMeters)
                ? RuleResult.Pass(RuleCodes.VisitLocationMismatch, $"Check-in {d:0} m from planned location.")
                : RuleResult.Flag(RuleCodes.VisitLocationMismatch, d > 5000 ? 40 : 25, $"Check-in is {d / 1000:0.0} km from the planned/party location (tolerance {c.LocationToleranceMeters:0} m)."));
        }

        if (c.DistanceFromPartyHistoryMeters is { } hist && hist > 2000)
            results.Add(RuleResult.Flag(RuleCodes.VisitUnusualLocation, 15, $"Check-in is {hist / 1000:0.0} km from where this party was visited before."));

        if (c.CheckInUtc is { } inUtc)
        {
            if (c.CheckOutUtc is { } outUtc)
            {
                var minutes = (outUtc - inUtc).TotalMinutes;
                if (minutes < 0)
                    results.Add(RuleResult.Flag(RuleCodes.VisitShortDuration, 30, "Check-out time is before check-in time."));
                else if (minutes < c.MinDurationMinutes)
                    results.Add(RuleResult.Flag(RuleCodes.VisitShortDuration, 15, $"Visit lasted only {minutes:0.#} min (minimum {c.MinDurationMinutes})."));
                if (c.CheckOutFix is not null && c.CheckInFix is not null)
                {
                    var moved = GeoMath.DistanceMeters(c.CheckInFix.Latitude, c.CheckInFix.Longitude, c.CheckOutFix.Latitude, c.CheckOutFix.Longitude);
                    if (moved > Math.Max(c.LocationToleranceMeters, 500))
                        results.Add(RuleResult.Flag(RuleCodes.VisitLocationMismatch, 10, $"Check-out is {moved:0} m away from check-in."));
                }
            }
            else if ((c.ServerReceivedUtc - inUtc).TotalHours > c.MaxOpenHours)
                results.Add(RuleResult.Flag(RuleCodes.VisitMissingCheckout, 20, $"Visit has been open for more than {c.MaxOpenHours} h without check-out."));
        }

        if (c.OverlappingVisits > 0)
            results.Add(RuleResult.Flag(RuleCodes.VisitOverlap, 25, $"Overlaps with {c.OverlappingVisits} other visit(s) of the same employee."));
        if (c.SamePartySameDay > 0)
            results.Add(RuleResult.Flag(RuleCodes.VisitDuplicate, 10, $"{c.SamePartySameDay} other visit(s) to the same party on the same day."));
        return results;
    }
}
