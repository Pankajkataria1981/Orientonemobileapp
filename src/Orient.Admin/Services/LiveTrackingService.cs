using System.Globalization;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Application.Tracking;
using Orient.Domain;

namespace Orient.Admin.Services;

public sealed class LiveRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? DepartmentID { get; set; }
    public string? DepartmentName { get; set; }
    public string? Designation { get; set; }
    public Guid? DutySessionID { get; set; }
    public bool OnDuty { get; set; }
    public int? TrackingIntervalSeconds { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public decimal? Speed { get; set; }
    public DateTime? LastFixUtc { get; set; }
    public DateTime? LastServerContactUtc { get; set; }
    public byte? BatteryLevel { get; set; }
    public bool? ChargingStatus { get; set; }
    public bool? MockLocationSignal { get; set; }
    public byte? LastEventType { get; set; }
    public DateTime? LastEventUtc { get; set; }
    public DateTime? LastSuccessfulSyncUtc { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
}

/// <summary>Live marker sent to the map (JSON, camelCase). Old fixes are never presented as current: the client shows "last seen x ago".</summary>
public sealed record LiveMarker
{
    public int EmployeeId { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public int? DepartmentId { get; init; }
    public string? Department { get; init; }
    public string? Designation { get; init; }
    public bool OnDuty { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
    public double? Accuracy { get; init; }
    public double? SpeedKmh { get; init; }
    public DateTime? LastFixUtc { get; init; }
    public DateTime? LastContactUtc { get; init; }
    public DateTime? LastSyncUtc { get; init; }
    public int? Battery { get; init; }
    public bool? Charging { get; init; }
    public bool Mock { get; init; }
    public byte Status { get; init; }
    public string StatusName { get; init; } = "";
    public int? AgeSeconds { get; init; }
    public string? LastEvent { get; init; }
    public int IntervalSeconds { get; init; }

    /// <summary>Change detection key (age is excluded on purpose; status transitions are included).</summary>
    public string ChangeKey => string.Create(CultureInfo.InvariantCulture,
        $"{Status}|{Lat}|{Lon}|{LastFixUtc:O}|{LastContactUtc:O}|{Battery}|{OnDuty}|{Mock}|{LastEvent}|{DepartmentId}|{LastSyncUtc:O}");
}

/// <summary>
/// Reads vw_AppLiveLocation (+ last device sync) and computes the live status with the shared
/// <see cref="LiveStatusCalculator"/> so the portal and the API agree.
/// </summary>
public sealed class LiveTrackingService(Db db, ISettingsProvider settings)
{
    private const string Sql = @"
SELECT l.EmployeeID, l.EmployeeCode, l.FullName, l.DepartmentID, l.DepartmentName, e.Designation, l.DutySessionID, l.OnDuty,
       l.TrackingIntervalSeconds, l.Latitude, l.Longitude, l.AccuracyMeters, l.Speed, l.LastFixUtc, l.LastServerContactUtc,
       l.BatteryLevel, l.ChargingStatus, l.MockLocationSignal, l.LastEventType, l.LastEventUtc,
       dev.LastSuccessfulSyncUtc, dev.LastHeartbeatUtc
FROM dbo.vw_AppLiveLocation AS l
JOIN dbo.AppEmployee AS e ON e.EmployeeID = l.EmployeeID
OUTER APPLY (SELECT TOP (1) d.LastSuccessfulSyncUtc, d.LastHeartbeatUtc FROM dbo.AppDeviceRegistration AS d
             WHERE d.EmployeeID = l.EmployeeID AND d.Status = 1 ORDER BY d.LastHeartbeatUtc DESC) AS dev
WHERE ";

    public async Task<IReadOnlyList<LiveMarker>> LoadAsync(DataScope? scope, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var where = "1 = 1";
        if (scope is not null) { where = scope.Sql("l.EmployeeID"); scope.AddTo(p); }
        using var cn = await db.OpenAsync(ct);
        var rows = (await cn.QueryAsync<LiveRow>(new CommandDefinition(Sql + where, p, cancellationToken: ct))).ToList();
        var now = DateTime.UtcNow;
        var result = new List<LiveMarker>(rows.Count);
        foreach (var r in rows) result.Add(await ToMarkerAsync(r, now, ct));
        return result;
    }

    private async Task<LiveMarker> ToMarkerAsync(LiveRow r, DateTime now, CancellationToken ct)
    {
        var eff = await settings.GetEffectiveAsync(r.EmployeeID, ct);
        var interval = r.TrackingIntervalSeconds ?? ParseInt(eff, SettingKeys.GPSUpdateIntervalSeconds, 300);
        var stale = ParseDouble(eff, SettingKeys.StaleLocationFactor, 2);
        var offline = ParseInt(eff, SettingKeys.OfflineAfterMinutes, 60);
        var (status, age) = LiveStatusCalculator.Compute(r.OnDuty, r.LastFixUtc, r.LastServerContactUtc,
            r.LastEventType is null ? null : (TrackingEventType)r.LastEventType.Value, now, interval, stale, offline);
        return new LiveMarker
        {
            EmployeeId = r.EmployeeID, Code = r.EmployeeCode, Name = r.FullName, DepartmentId = r.DepartmentID, Department = r.DepartmentName,
            Designation = r.Designation, OnDuty = r.OnDuty,
            Lat = (double?)r.Latitude, Lon = (double?)r.Longitude, Accuracy = (double?)r.AccuracyMeters,
            SpeedKmh = r.Speed is null ? null : Math.Round((double)r.Speed.Value * 3.6, 1),
            LastFixUtc = Utc(r.LastFixUtc), LastContactUtc = Utc(r.LastServerContactUtc), LastSyncUtc = Utc(r.LastSuccessfulSyncUtc),
            Battery = r.BatteryLevel, Charging = r.ChargingStatus, Mock = r.MockLocationSignal == true,
            Status = (byte)status, StatusName = Labels.LiveStatus(status), AgeSeconds = age,
            LastEvent = r.LastEventType is null ? null : Labels.TrackingEvent(r.LastEventType), IntervalSeconds = interval
        };
    }

    private static DateTime? Utc(DateTime? d) => d is null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc);

    private static int ParseInt(IReadOnlyDictionary<string, string> s, string key, int fallback) =>
        s.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : fallback;

    private static double ParseDouble(IReadOnlyDictionary<string, string> s, string key, double fallback) =>
        s.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : fallback;
}
