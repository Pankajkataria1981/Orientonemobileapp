using Orient.Contracts;
using Orient.Domain;

namespace Orient.Application.Tracking;

public sealed record RawPoint(Guid Id, double Latitude, double Longitude, double? AccuracyMeters, double? SpeedMps, double? HeadingDegrees,
    DateTime CaptureUtc, int? BatteryPercent, bool Mock);

public sealed record DiagnosticEvent(DateTime CaptureUtc, TrackingEventType Type);

public sealed record RouteOptions
{
    /// <summary>A gap longer than this breaks the route into a new segment (never drawn as a line).</summary>
    public TimeSpan GapThreshold { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Points with worse accuracy are excluded from distance (still returned for display).</summary>
    public double MaxAccuracyForDistanceMeters { get; init; } = 100;
    /// <summary>Stop = stayed within this radius for at least StopMinDuration.</summary>
    public double StopRadiusMeters { get; init; } = 100;
    public TimeSpan StopMinDuration { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Implied speed above which a jump is treated as GPS noise for distance (km/h).</summary>
    public double MaxPlausibleSpeedKmh { get; init; } = 150;
}

/// <summary>
/// Builds an honest route from recorded GPS points: chronological, split into segments at gaps, with stoppages
/// and GPS-derived distance (only within segments, ignoring poor-accuracy points and impossible jumps).
/// </summary>
public static class RouteAnalyzer
{
    public static RouteResponse Build(int employeeId, DateTime fromUtc, DateTime toUtc, IEnumerable<RawPoint> raw,
        IEnumerable<DiagnosticEvent>? diagnostics = null, RouteOptions? options = null)
    {
        options ??= new RouteOptions();
        var pts = raw.Where(p => GeoMath.IsValidCoordinate(p.Latitude, p.Longitude))
                     .GroupBy(p => p.Id).Select(g => g.First())
                     .OrderBy(p => p.CaptureUtc).ToList();
        var diag = (diagnostics ?? Array.Empty<DiagnosticEvent>()).OrderBy(d => d.CaptureUtc).ToList();

        var points = new List<RoutePointDto>(pts.Count);
        var gaps = new List<RouteGapDto>();
        var segment = 0;
        double distanceMeters = 0;
        RawPoint? lastGood = null;

        // Gap at the start of the window
        if (pts.Count > 0 && pts[0].CaptureUtc - fromUtc > options.GapThreshold)
            gaps.Add(Gap(fromUtc, pts[0].CaptureUtc, diag));

        for (var i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (i > 0)
            {
                var prev = pts[i - 1];
                if (p.CaptureUtc - prev.CaptureUtc > options.GapThreshold)
                {
                    gaps.Add(Gap(prev.CaptureUtc, p.CaptureUtc, diag));
                    segment++;
                    lastGood = null;
                }
            }

            var goodAccuracy = p.AccuracyMeters is null || p.AccuracyMeters <= options.MaxAccuracyForDistanceMeters;
            if (goodAccuracy && !p.Mock)
            {
                if (lastGood is not null)
                {
                    var d = GeoMath.DistanceMeters(lastGood.Latitude, lastGood.Longitude, p.Latitude, p.Longitude);
                    var hours = (p.CaptureUtc - lastGood.CaptureUtc).TotalHours;
                    var speedKmh = hours > 0 ? d / 1000.0 / hours : double.PositiveInfinity;
                    if (speedKmh <= options.MaxPlausibleSpeedKmh) distanceMeters += d;
                }
                lastGood = p;
            }

            points.Add(new RoutePointDto
            {
                GpsEventId = p.Id, Latitude = p.Latitude, Longitude = p.Longitude, AccuracyMeters = p.AccuracyMeters,
                SpeedMps = p.SpeedMps, HeadingDegrees = p.HeadingDegrees, CaptureUtc = p.CaptureUtc,
                BatteryPercent = p.BatteryPercent, MockSignal = p.Mock, Segment = segment
            });
        }

        // Gap at the end of the window (only up to "now" — the caller clamps toUtc)
        if (pts.Count > 0 && toUtc - pts[^1].CaptureUtc > options.GapThreshold)
            gaps.Add(Gap(pts[^1].CaptureUtc, toUtc, diag));

        return new RouteResponse
        {
            EmployeeId = employeeId,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Points = points,
            Gaps = gaps,
            Stops = DetectStops(pts, options),
            GpsDistanceKm = Math.Round(distanceMeters / 1000.0, 2)
        };
    }

    private static RouteGapDto Gap(DateTime from, DateTime to, List<DiagnosticEvent> diag)
    {
        var reason = diag.Where(d => d.CaptureUtc >= from && d.CaptureUtc <= to && d.Type != TrackingEventType.Location)
                         .Select(d => d.Type.ToString()).Distinct().ToList();
        return new RouteGapDto
        {
            FromUtc = from, ToUtc = to, Minutes = (int)Math.Round((to - from).TotalMinutes),
            Reason = reason.Count > 0 ? string.Join(", ", reason) : null
        };
    }

    /// <summary>Greedy cluster: consecutive points within StopRadius of the cluster anchor, lasting ≥ StopMinDuration.</summary>
    public static IReadOnlyList<RouteStopDto> DetectStops(IReadOnlyList<RawPoint> pts, RouteOptions options)
    {
        var stops = new List<RouteStopDto>();
        var i = 0;
        while (i < pts.Count)
        {
            var anchor = pts[i];
            var j = i + 1;
            double sumLat = anchor.Latitude, sumLon = anchor.Longitude;
            while (j < pts.Count
                   && GeoMath.DistanceMeters(anchor.Latitude, anchor.Longitude, pts[j].Latitude, pts[j].Longitude) <= options.StopRadiusMeters
                   && pts[j].CaptureUtc - pts[j - 1].CaptureUtc <= options.GapThreshold)
            {
                sumLat += pts[j].Latitude; sumLon += pts[j].Longitude; j++;
            }
            var duration = pts[j - 1].CaptureUtc - anchor.CaptureUtc;
            if (j - i >= 2 && duration >= options.StopMinDuration)
            {
                var n = j - i;
                stops.Add(new RouteStopDto
                {
                    Latitude = sumLat / n, Longitude = sumLon / n, FromUtc = anchor.CaptureUtc, ToUtc = pts[j - 1].CaptureUtc,
                    Minutes = (int)Math.Round(duration.TotalMinutes)
                });
                i = j;
            }
            else i++;
        }
        return stops;
    }
}

/// <summary>Computes the live status of an employee's location. A historical fix is never presented as current.</summary>
public static class LiveStatusCalculator
{
    public static (LiveTrackingStatus Status, int? AgeSeconds) Compute(bool onDuty, DateTime? lastFixUtc, DateTime? lastServerContactUtc,
        TrackingEventType? lastEventType, DateTime nowUtc, int intervalSeconds, double staleFactor, int offlineAfterMinutes)
    {
        int? age = lastFixUtc is null ? null : (int)Math.Max(0, (nowUtc - lastFixUtc.Value).TotalSeconds);
        if (!onDuty) return (LiveTrackingStatus.DutyEnded, age);
        if (lastServerContactUtc is null || (nowUtc - lastServerContactUtc.Value).TotalMinutes > offlineAfterMinutes)
            return (LiveTrackingStatus.Offline, age);
        if (lastEventType is TrackingEventType.GpsUnavailable or TrackingEventType.PermissionDenied or TrackingEventType.LocationServicesOff)
            return (LiveTrackingStatus.GpsUnavailable, age);
        if (age is null) return (LiveTrackingStatus.GpsUnavailable, null);
        if (age <= intervalSeconds * 1.5) return (LiveTrackingStatus.TrackingActive, age);
        if (age <= intervalSeconds * staleFactor) return (LiveTrackingStatus.LocationFresh, age);
        return (LiveTrackingStatus.LocationStale, age);
    }
}
