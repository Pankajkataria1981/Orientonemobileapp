using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Orient.Application.Common;
using Orient.Application.Tracking;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

/// <summary>GPS batch ingestion (TVP + usp_AppEmployeeGPSLog_InsertBatch), live status and route history.</summary>
public sealed class TrackingService(IngestionSupport s, EmployeeDirectory directory, DeviceSecurity.DeviceSecurityService security)
{
    private static DataTable NewTable()
    {
        var t = new DataTable();
        // Column order MUST match dbo.GpsPointTableType.
        t.Columns.Add("GPSEventID", typeof(Guid));
        t.Columns.Add("DutySessionID", typeof(Guid));
        t.Columns.Add("EventType", typeof(byte));
        t.Columns.Add("Latitude", typeof(double));
        t.Columns.Add("Longitude", typeof(double));
        t.Columns.Add("AccuracyMeters", typeof(double));
        t.Columns.Add("SpeedMps", typeof(double));
        t.Columns.Add("HeadingDegrees", typeof(double));
        t.Columns.Add("AltitudeMeters", typeof(double));
        t.Columns.Add("DeviceCaptureTimeUtc", typeof(DateTime));
        t.Columns.Add("FixTimeUtc", typeof(DateTime));
        t.Columns.Add("BatteryPercent", typeof(short));
        t.Columns.Add("IsCharging", typeof(bool));
        t.Columns.Add("Provider", typeof(string));
        t.Columns.Add("MockLocationSignal", typeof(bool));
        t.Columns.Add("TrackingSettingsVersion", typeof(long));
        return t;
    }

    private static object Db0(object? v) => v ?? DBNull.Value;

    private sealed class BatchSummary
    {
        public Guid BatchID { get; set; }
        public int Received { get; set; }
        public int Inserted { get; set; }
        public int Duplicates { get; set; }
        public int Rejected { get; set; }
    }

    public async Task<GpsBatchResponse> IngestAsync(CallerContext caller, GpsBatchRequest req, CancellationToken ct)
    {
        RequestValidators.Validate(req);
        var now = s.Clock.UtcNow;
        var rejected = new List<Guid>();
        var table = NewTable();
        foreach (var p in req.Points.GroupBy(p => p.GpsEventId).Select(g => g.First()))
        {
            if (RequestValidators.GpsPointRejectReason(p, now) is not null) { rejected.Add(p.GpsEventId); continue; }
            table.Rows.Add(p.GpsEventId, Db0(p.DutySessionId), (byte)p.EventType, Db0(p.Latitude), Db0(p.Longitude), Db0(p.AccuracyMeters), Db0(p.SpeedMps),
                Db0(p.HeadingDegrees), Db0(p.AltitudeMeters), DateTime.SpecifyKind(p.DeviceCaptureTimeUtc, DateTimeKind.Unspecified), Db0(p.FixTimeUtc),
                p.BatteryPercent is { } b ? (short)Math.Clamp(b, short.MinValue, short.MaxValue) : DBNull.Value, Db0(p.IsCharging),
                p.Provider is null ? DBNull.Value : p.Provider, p.MockLocationSignal, p.TrackingSettingsVersion);
        }

        using var cn = await s.Factory.OpenAsync(ct);
        BatchSummary summary;
        List<Guid> accepted;
        try
        {
            using var grid = await cn.QueryMultipleAsync(new CommandDefinition("dbo.usp_AppEmployeeGPSLog_InsertBatch", new
            {
                EmployeeID = caller.EmployeeId, DeviceID = caller.DeviceId, BatchID = req.BatchId, DeviceClockUtc = caller.DeviceClockUtc,
                Points = table.AsTableValuedParameter("dbo.GpsPointTableType")
            }, commandType: CommandType.StoredProcedure, commandTimeout: 60, cancellationToken: ct));
            summary = await grid.ReadSingleAsync<BatchSummary>();
            accepted = (await grid.ReadAsync<Guid>()).ToList();
            rejected.AddRange((await grid.ReadAsync<(Guid GPSEventID, string Reason)>()).Select(r => r.GPSEventID));
        }
        catch (SqlException ex) when (ex.Number == 50400)
        {
            throw OrientApiException.Forbidden("This device is not registered to the signed-in employee.");
        }
        catch (SqlException ex) when (ex.Number == 50401)
        {
            throw OrientApiException.Conflict("This batch id was already used by another employee.");
        }

        // Server-side location integrity (design §3): Source 'S' events + SuspiciousLocationJump alert; never fails the upload.
        var acceptedSet = accepted.ToHashSet();
        var samples = req.Points.Where(p => acceptedSet.Contains(p.GpsEventId) && p.EventType == TrackingEventType.Location && p.Latitude is not null && p.Longitude is not null)
            .GroupBy(p => p.GpsEventId).Select(g => g.First())
            .Select(p => new Application.Security.LocationSample(p.GpsEventId, DateTime.SpecifyKind(p.FixTimeUtc ?? p.DeviceCaptureTimeUtc, DateTimeKind.Utc),
                p.Latitude!.Value, p.Longitude!.Value, p.AccuracyMeters, p.MockLocationSignal)).ToList();
        await security.AnalyzeGpsBatchAsync(caller, samples, ct);

        return new GpsBatchResponse
        {
            BatchId = req.BatchId, Received = req.Points.Count, Inserted = summary.Inserted, Duplicates = summary.Duplicates,
            AcceptedIds = accepted, RejectedIds = rejected.Distinct().ToList()
        };
    }

    // ------------------------------------------------------------------ Live status
    private sealed class LiveRow
    {
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public string? DepartmentName { get; set; }
        public bool OnDuty { get; set; }
        public int? TrackingIntervalSeconds { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyMeters { get; set; }
        public DateTime? LastFixUtc { get; set; }
        public DateTime? LastServerContactUtc { get; set; }
        public byte? BatteryLevel { get; set; }
        public bool? ChargingStatus { get; set; }
        public bool? MockLocationSignal { get; set; }
        public byte? LastEventType { get; set; }
    }

    private const string LiveSelect = """
        SELECT v.EmployeeID, v.EmployeeCode, v.FullName, v.DepartmentName, v.OnDuty, v.TrackingIntervalSeconds, v.Latitude, v.Longitude, v.AccuracyMeters,
               v.LastFixUtc, v.LastServerContactUtc, v.BatteryLevel, v.ChargingStatus, v.MockLocationSignal, v.LastEventType
        FROM dbo.vw_AppLiveLocation AS v
        """;

    private async Task<LiveLocationDto> MapAsync(LiveRow r, DateTime now, CancellationToken ct)
    {
        var interval = r.TrackingIntervalSeconds ?? await s.Settings.GetIntAsync(SettingKeys.GPSUpdateIntervalSeconds, 300, r.EmployeeID, ct);
        var stale = (double)await s.Settings.GetDecimalAsync(SettingKeys.StaleLocationFactor, 2m, r.EmployeeID, ct);
        var offline = await s.Settings.GetIntAsync(SettingKeys.OfflineAfterMinutes, 60, r.EmployeeID, ct);
        var (status, age) = LiveStatusCalculator.Compute(r.OnDuty, Db.Utc(r.LastFixUtc), Db.Utc(r.LastServerContactUtc),
            r.LastEventType is null ? null : (TrackingEventType)r.LastEventType, now, interval, stale, offline);
        return new LiveLocationDto
        {
            EmployeeId = r.EmployeeID, EmployeeCode = r.EmployeeCode, FullName = r.FullName, Department = r.DepartmentName, OnDuty = r.OnDuty,
            Latitude = (double?)r.Latitude, Longitude = (double?)r.Longitude, AccuracyMeters = (double?)r.AccuracyMeters,
            LastFixUtc = Db.Utc(r.LastFixUtc), LastServerContactUtc = Db.Utc(r.LastServerContactUtc), BatteryPercent = r.BatteryLevel, IsCharging = r.ChargingStatus,
            Status = status, AgeSeconds = age, MockSignal = r.MockLocationSignal == true
        };
    }

    public async Task<LiveLocationDto> MyStatusAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<LiveRow>(new CommandDefinition(LiveSelect + " WHERE v.EmployeeID = @me", new { me = caller.EmployeeId }, cancellationToken: ct))
                  ?? throw OrientApiException.NotFound("Employee not found or inactive.");
        return await MapAsync(row, s.Clock.UtcNow, ct);
    }

    public async Task<IReadOnlyList<LiveLocationDto>> LatestAsync(CallerContext caller, int? departmentId, bool onDutyOnly, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var p = new DynamicParameters(EmployeeDirectory.ScopeParams(caller));
        p.Add("filterDept", departmentId);
        p.Add("onDutyOnly", onDutyOnly);
        // tracking.view.all: tracking endpoints ignore the data scope (design §1.3)
        var scope = caller.Has(Permissions.TrackingViewAll) ? "1 = 1" : EmployeeDirectory.ScopePredicate("v");
        var rows = (await cn.QueryAsync<LiveRow>(new CommandDefinition(LiveSelect + $"""
             WHERE {scope} AND (@filterDept IS NULL OR v.DepartmentID = @filterDept) AND (@onDutyOnly = 0 OR v.OnDuty = 1)
             ORDER BY v.FullName
            """, p, cancellationToken: ct))).ToList();
        var now = s.Clock.UtcNow;
        var result = new List<LiveLocationDto>(rows.Count);
        foreach (var r in rows) result.Add(await MapAsync(r, now, ct));
        if (rows.Any(r => r.EmployeeID != caller.EmployeeId))
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, null, "LiveLocation", "vw_AppLiveLocation", null, caller.IpAddress,
                $"{rows.Count(r => r.EmployeeID != caller.EmployeeId)} employees (scope {caller.DataScope})", ct);
        return result;
    }

    // ------------------------------------------------------------------ Route
    private sealed class PointRow
    {
        public Guid GPSEventID { get; set; }
        public byte EventType { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyMeters { get; set; }
        public decimal? Speed { get; set; }
        public decimal? Heading { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public byte? BatteryLevel { get; set; }
        public bool MockLocationSignal { get; set; }
    }

    public async Task<RouteResponse> RouteAsync(CallerContext caller, int? employeeId, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var subjectId = employeeId ?? caller.EmployeeId;
        // design §8: own route ⇒ tracking.own; others ⇒ tracking.view.history + scope, or tracking.view.all (scope ignored)
        if (subjectId == caller.EmployeeId)
        {
            if (!caller.Has(Permissions.TrackingOwn)) throw OrientApiException.Forbidden("You do not have permission to view your route.");
        }
        else if (caller.Has(Permissions.TrackingViewAll))
        {
            if (await directory.GetScopeInfoAsync(subjectId, ct) is null) throw OrientApiException.NotFound("Employee not found.");
        }
        else await directory.EnsureCanAccessAsync(caller, subjectId, Permissions.TrackingViewHistory, ct);
        var now = s.Clock.UtcNow;
        var to = toUtc ?? now;
        if (to > now) to = now; // never extend a route (or a trailing gap) into the future
        var from = fromUtc ?? to.AddHours(-24);
        if (from >= to) throw OrientApiException.Validation("fromUtc", "fromUtc must be before toUtc.");
        if ((to - from).TotalDays > 31) throw OrientApiException.Validation("fromUtc", "The range may not exceed 31 days.");

        using var cn = await s.Factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<PointRow>(new CommandDefinition("""
            SELECT TOP (50000) GPSEventID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, DeviceCaptureTimeUtc, BatteryLevel, MockLocationSignal
            FROM dbo.AppEmployeeGPSLog
            WHERE EmployeeID = @emp AND DeviceCaptureTimeUtc >= @from AND DeviceCaptureTimeUtc <= @to
            ORDER BY DeviceCaptureTimeUtc
            """, new { emp = subjectId, from, to }, commandTimeout: 60, cancellationToken: ct))).ToList();

        var interval = await s.Settings.GetIntAsync(SettingKeys.GPSUpdateIntervalSeconds, 300, subjectId, ct);
        var factor = (double)await s.Settings.GetDecimalAsync(SettingKeys.GpsGapFactor, 3m, subjectId, ct);
        var route = RouteAnalyzer.Build(subjectId, from, to,
            rows.Where(r => r.EventType == (byte)TrackingEventType.Location && r.Latitude is not null && r.Longitude is not null)
                .Select(r => new RawPoint(r.GPSEventID, (double)r.Latitude!.Value, (double)r.Longitude!.Value, (double?)r.AccuracyMeters, (double?)r.Speed,
                    (double?)r.Heading, Db.Utc(r.DeviceCaptureTimeUtc), r.BatteryLevel, r.MockLocationSignal)),
            rows.Where(r => r.EventType != (byte)TrackingEventType.Location).Select(r => new DiagnosticEvent(Db.Utc(r.DeviceCaptureTimeUtc), (TrackingEventType)r.EventType)),
            new RouteOptions { GapThreshold = TimeSpan.FromSeconds(Math.Max(60, interval * factor)) });

        if (subjectId != caller.EmployeeId)
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, subjectId, "RouteHistory", "AppEmployeeGPSLog", null, caller.IpAddress,
                $"{from:O} – {to:O}, {route.Points.Count} points", ct);
        return route;
    }
}
