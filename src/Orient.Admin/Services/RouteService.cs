using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Application.Abstractions;
using Orient.Application.Tracking;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Admin.Services;

public sealed class RouteResult
{
    public RouteResponse Route { get; init; } = new();
    public IReadOnlyList<RouteEvent> Events { get; init; } = Array.Empty<RouteEvent>();
    public IReadOnlyList<DutySessionRow> Sessions { get; init; } = Array.Empty<DutySessionRow>();
    public int DiagnosticCount { get; init; }
    public TimeSpan GapThreshold { get; init; }
    public int IntervalSeconds { get; init; }
}

/// <summary>
/// Route reconstruction with the shared <see cref="RouteAnalyzer"/> (segments split at gaps, stops, GPS-derived distance),
/// so the portal and the API produce identical routes. Gap threshold = GPS interval × GpsGapFactor (effective settings).
/// </summary>
public sealed class RouteService(TrackingRepository repo, ISettingsProvider settings)
{
    public async Task<RouteResult> BuildAsync(int employeeId, DateTime fromUtc, DateTime toUtc, Guid? dutySessionId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (toUtc > now) toUtc = now;                     // never invent a gap into the future
        if (toUtc <= fromUtc) toUtc = fromUtc.AddMinutes(1);

        var sessions = await repo.DutySessionsAsync(employeeId, fromUtc, toUtc, ct);
        var rows = await repo.GpsAsync(employeeId, fromUtc, toUtc, dutySessionId, ct);
        var events = await repo.EventsAsync(employeeId, fromUtc, toUtc, ct);

        var interval = dutySessionId is not null
            ? sessions.FirstOrDefault(s => s.DutySessionID == dutySessionId)?.TrackingIntervalSeconds
            : null;
        interval ??= await settings.GetIntAsync(SettingKeys.GPSUpdateIntervalSeconds, 300, employeeId, ct);
        var factor = await settings.GetDecimalAsync(SettingKeys.GpsGapFactor, 3m, employeeId, ct);
        var gap = TimeSpan.FromSeconds(Math.Max(60, (double)(interval.Value * factor)));

        var raw = rows.Where(r => r.EventType == (byte)TrackingEventType.Location && r.Latitude is not null && r.Longitude is not null)
            .Select(r => new RawPoint(r.GPSEventID, (double)r.Latitude!.Value, (double)r.Longitude!.Value, (double?)r.AccuracyMeters,
                (double?)r.Speed, (double?)r.Heading, DateTime.SpecifyKind(r.DeviceCaptureTimeUtc, DateTimeKind.Utc), r.BatteryLevel, r.MockLocationSignal));
        var diag = rows.Where(r => r.EventType != (byte)TrackingEventType.Location)
            .Select(r => new DiagnosticEvent(DateTime.SpecifyKind(r.DeviceCaptureTimeUtc, DateTimeKind.Utc), (TrackingEventType)r.EventType)).ToList();

        var route = RouteAnalyzer.Build(employeeId, fromUtc, toUtc, raw, diag, new Orient.Application.Tracking.RouteOptions { GapThreshold = gap });
        return new RouteResult
        {
            Route = route, Events = events, Sessions = sessions, DiagnosticCount = diag.Count, GapThreshold = gap, IntervalSeconds = interval.Value
        };
    }

    public static ReportTable ToTable(RouteResult r, EmployeeBrief e, PortalTime time, string window)
    {
        var t = new ReportTable { Title = $"Route history — {e.FullName} ({e.EmployeeCode})", Subtitle = window }
            .Col("time", "Capture time (local)").Col("segment", "Segment", numeric: true).Col("lat", "Latitude", numeric: true)
            .Col("lon", "Longitude", numeric: true).Col("acc", "Accuracy (m)", numeric: true).Col("speed", "Speed (km/h)", numeric: true)
            .Col("battery", "Battery %", numeric: true).Col("mock", "Mock signal");
        foreach (var p in r.Route.Points)
            t.Rows.Add(new object?[] { time.ToLocal(p.CaptureUtc), p.Segment + 1, Math.Round(p.Latitude, 6), Math.Round(p.Longitude, 6),
                p.AccuracyMeters is null ? null : Math.Round(p.AccuracyMeters.Value, 1),
                p.SpeedMps is null ? null : Math.Round(p.SpeedMps.Value * 3.6, 1), p.BatteryPercent, p.MockSignal });
        t.Notes.Add($"GPS-estimated distance (not odometer): {r.Route.GpsDistanceKm:0.00} km. Segments are split where no GPS fix was received for more than {r.GapThreshold.TotalMinutes:0} minutes.");
        foreach (var g in r.Route.Gaps)
            t.Notes.Add($"Missing interval: {time.Format(g.FromUtc)} → {time.Format(g.ToUtc)} ({g.Minutes} min){(g.Reason is null ? "" : " — " + g.Reason)}");
        return t;
    }
}
