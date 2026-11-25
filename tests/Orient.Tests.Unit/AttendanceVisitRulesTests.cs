using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Tests.Unit;

public class AttendanceVisitRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 17, 3, 30, 0, DateTimeKind.Utc);
    private static readonly GeofenceTarget Office = new("Head Office", 28.535517, 77.391029, 200);

    private static AttendanceSubmitRequest Att(double lat, double lon, double acc = 10, bool selfie = true, int faces = 1) => new()
    {
        AttendanceId = Guid.NewGuid(),
        Category = AttendanceCategory.Office,
        DeviceCaptureTimeUtc = Now,
        Location = new GeoFix { Latitude = lat, Longitude = lon, AccuracyMeters = acc, FixTimeUtc = Now },
        Evidence = selfie ? new[] { new EvidenceRef { EvidenceId = Guid.NewGuid(), Kind = EvidenceKind.AttendanceSelfie, FacesDetected = faces } } : Array.Empty<EvidenceRef>()
    };

    [Fact]
    public void Inside_geofence_passes()
    {
        var (results, distance, inside) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = Att(28.5356, 77.3911), ServerReceivedUtc = Now, Target = Office });
        Assert.True(inside);
        Assert.True(distance < 50);
        Assert.All(results, r => Assert.True(r.Passed, r.Explanation));
    }

    [Fact]
    public void Outside_geofence_is_flagged_with_distance()
    {
        // ~1.1 km north
        var (results, distance, inside) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = Att(28.5455, 77.391029), ServerReceivedUtc = Now, Target = Office });
        Assert.False(inside);
        Assert.InRange(distance!.Value, 1000, 1200);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.Geofence && !r.Passed);
    }

    [Fact]
    public void Missing_selfie_and_multiple_faces_are_flagged()
    {
        var (noSelfie, _, _) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = Att(28.5356, 77.3911, selfie: false), ServerReceivedUtc = Now, Target = Office });
        Assert.Contains(noSelfie, r => r.RuleCode == RuleCodes.SelfieMissing);

        var (twoFaces, _, _) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = Att(28.5356, 77.3911, faces: 2), ServerReceivedUtc = Now, Target = Office });
        Assert.Contains(twoFaces, r => r.RuleCode == RuleCodes.SelfieFaceCount);
    }

    [Fact]
    public void Missing_gps_is_flagged_and_no_coordinates_invented()
    {
        var req = Att(0, 0) with { Location = null };
        var (results, distance, inside) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = req, ServerReceivedUtc = Now, Target = Office });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.GpsMissing);
        Assert.Null(distance);
        Assert.Null(inside);
    }

    [Fact]
    public void Future_device_clock_is_flagged()
    {
        var req = Att(28.5356, 77.3911) with { DeviceCaptureTimeUtc = Now.AddHours(2) };
        var (results, _, _) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = req, ServerReceivedUtc = Now, Target = Office });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.ClockSkew && !r.Passed);
    }

    [Fact]
    public void Offline_attendance_arriving_late_is_not_flagged_for_clock()
    {
        var req = Att(28.5356, 77.3911) with { CapturedOffline = true };
        var (results, _, _) = AttendanceRules.Evaluate(new AttendanceCheckContext { Request = req, ServerReceivedUtc = Now.AddDays(2), Target = Office });
        Assert.DoesNotContain(results, r => r.RuleCode == RuleCodes.ClockSkew && !r.Passed);
    }

    [Fact]
    public void Visit_short_duration_overlap_and_location_mismatch_are_flagged()
    {
        var fix = new GeoFix { Latitude = 28.70, Longitude = 77.10, AccuracyMeters = 10, FixTimeUtc = Now };
        var results = VisitRules.Evaluate(new VisitCheckContext
        {
            ServerReceivedUtc = Now.AddMinutes(5),
            CheckInUtc = Now, CheckOutUtc = Now.AddMinutes(2),
            CheckInFix = fix, CheckOutFix = fix,
            ExpectedLatitude = 28.60, ExpectedLongitude = 77.20,
            CheckInSelfie = new EvidenceRef { Kind = EvidenceKind.VisitCheckInSelfie, FacesDetected = 1 },
            OverlappingVisits = 1
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.VisitShortDuration);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.VisitOverlap);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.VisitLocationMismatch);
    }

    [Fact]
    public void Visit_open_too_long_is_flagged_missing_checkout()
    {
        var fix = new GeoFix { Latitude = 28.70, Longitude = 77.10, AccuracyMeters = 10, FixTimeUtc = Now };
        var results = VisitRules.Evaluate(new VisitCheckContext
        {
            ServerReceivedUtc = Now.AddHours(12), CheckInUtc = Now, CheckInFix = fix, CapturedOffline = true,
            CheckInSelfie = new EvidenceRef { Kind = EvidenceKind.VisitCheckInSelfie, FacesDetected = 1 }, MaxOpenHours = 10
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.VisitMissingCheckout);
    }
}
