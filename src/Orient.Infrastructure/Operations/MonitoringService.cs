using System.Data;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Operations;

public sealed class MonitoringOptions
{
    public const string Section = "Workers:Monitoring";
    public int IntervalSeconds { get; set; } = 300;
    public int LowBatteryPercent { get; set; } = 15;
    /// <summary>Local time after which a field employee without a check-in today raises MissingAttendance.</summary>
    public string MissingAttendanceAfterLocal { get; set; } = "11:00";
    /// <summary>Working days for the missing-attendance check (there is no holiday calendar in the schema).</summary>
    public string WorkingDays { get; set; } = "Mon,Tue,Wed,Thu,Fri,Sat";
    public int SyncBacklogTransactions { get; set; } = 20;
    public int SyncBacklogGpsPoints { get; set; } = 2000;
    public int SyncStaleHours { get; set; } = 6;
    public int MissingEvidenceHours { get; set; } = 6;
}

/// <summary>
/// Operational monitoring (one pass every IntervalSeconds): GPS not updating, device offline, low battery, location permission/services off,
/// missing attendance, missed planned visits, visits not checked out, sync backlog, evidence never uploaded, and server-side auto-close of
/// duty sessions after the duty window. Alerts go through usp_AppAlert_Raise (dedup keys; repeated detections bump OccurrenceCount).
/// </summary>
public sealed class MonitoringService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IOptions<MonitoringOptions> options,
    ILogger<MonitoringService> logger)
{
    private readonly MonitoringOptions _o = options.Value;

    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var (name, check) in new (string, Func<CancellationToken, Task<int>>)[]
                 {
                     ("auto-close duty", AutoCloseDutyAsync), ("tracking", TrackingAsync), ("missing attendance", MissingAttendanceAsync),
                     ("missed visits", MissedVisitsAsync), ("open visits", OpenVisitsAsync), ("sync backlog", SyncBacklogAsync), ("missing evidence", MissingEvidenceAsync),
                     ("location permission revoked", LocationPermissionRevokedAsync), ("device-reported location risk", DeviceReportedLocationRiskAsync),
                     ("leave pending", LeavePendingAsync)
                 })
        {
            try
            {
                var n = await check(ct);
                if (n > 0) logger.LogInformation("Monitoring {Check}: {Count} item(s)", name, n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
            {
                logger.LogError(ex, "Monitoring check {Check} failed", name);
            }
        }
    }

    private sealed class ActiveDuty
    {
        public Guid DutySessionID { get; set; }
        public int EmployeeID { get; set; }
        public Guid DeviceID { get; set; }
        public DateTime DeviceStartTimeUtc { get; set; }
        public DateTime StartDateLocal { get; set; }
    }

    /// <summary>AutoEndDutyAtWindowEnd: duty sessions still active after TrackingDutyEndLocal of their start date are closed (AutoClosed).</summary>
    public async Task<int> AutoCloseDutyAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var active = (await cn.QueryAsync<ActiveDuty>(new CommandDefinition(
            "SELECT DutySessionID, EmployeeID, DeviceID, DeviceStartTimeUtc, StartDateLocal FROM dbo.AppDutySession WHERE Status = 1", cancellationToken: ct))).ToList();
        var now = clock.UtcNow;
        var closed = 0;
        foreach (var d in active)
        {
            if (!await settings.GetBoolAsync(SettingKeys.AutoEndDutyAtWindowEnd, true, d.EmployeeID, ct)) continue;
            var endLocal = BusinessTime.ParseTime(await settings.GetAsync(SettingKeys.TrackingDutyEndLocal, d.EmployeeID, ct), new TimeSpan(21, 0, 0));
            var windowEnd = clock.LocalToUtc(d.StartDateLocal.Date + endLocal);
            if (windowEnd <= d.DeviceStartTimeUtc) windowEnd = windowEnd.AddDays(1);
            if (now <= windowEnd) continue;
            var n = await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppDutySession SET Status = 3, EndReason = 'DutyWindowExpired', ServerEndReceivedUtc = @now, UpdatedUtc = @now
                WHERE DutySessionID = @id AND Status = 1
                """, new { id = d.DutySessionID, now }, cancellationToken: ct));
            if (n == 0) continue;
            closed++;
            await OpsWriter.TimelineAsync(cn, null, d.EmployeeID, ActivityType.DutyEnd, windowEnd, clock.LocalDate(windowEnd),
                "Duty auto-closed at the end of the duty window", d.DeviceID, refType: OwnerType.DutySession, refId: d.DutySessionID, ct: ct);
        }
        return closed;
    }

    private sealed class LiveRow
    {
        public int EmployeeID { get; set; }
        public string FullName { get; set; } = "";
        public int? DepartmentID { get; set; }
        public int? TrackingIntervalSeconds { get; set; }
        public DateTime? LastFixUtc { get; set; }
        public DateTime? LastServerContactUtc { get; set; }
        public byte? LastEventType { get; set; }
        public Guid? DeviceID { get; set; }
        public DateTime? LastHeartbeatUtc { get; set; }
        public DateTime? DeviceLastSeenUtc { get; set; }
        public byte? DeviceBattery { get; set; }
        public bool? DeviceCharging { get; set; }
        public bool? LocationPermissionGranted { get; set; }
        public bool? BackgroundLocationGranted { get; set; }
        public bool? LocationServicesEnabled { get; set; }
    }

    public async Task<int> TrackingAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<LiveRow>(new CommandDefinition("""
            SELECT v.EmployeeID, v.FullName, v.DepartmentID, v.TrackingIntervalSeconds, v.LastFixUtc, v.LastServerContactUtc, v.LastEventType,
                   d.DeviceID, d.LastHeartbeatUtc, d.LastSeenUtc AS DeviceLastSeenUtc, d.BatteryPercent AS DeviceBattery, d.IsCharging AS DeviceCharging,
                   d.LocationPermissionGranted, d.BackgroundLocationGranted, d.LocationServicesEnabled
            FROM dbo.vw_AppLiveLocation AS v
            JOIN dbo.AppDutySession AS s ON s.DutySessionID = v.DutySessionID
            LEFT JOIN dbo.AppDeviceRegistration AS d ON d.DeviceID = s.DeviceID
            WHERE v.OnDuty = 1
            """, cancellationToken: ct))).ToList();
        var now = clock.UtcNow;
        var today = clock.TodayLocal().ToString("yyyyMMdd");
        var raised = 0;
        foreach (var r in rows)
        {
            var interval = r.TrackingIntervalSeconds ?? await settings.GetIntAsync(SettingKeys.GPSUpdateIntervalSeconds, 300, r.EmployeeID, ct);
            var offlineMinutes = await settings.GetIntAsync(SettingKeys.OfflineAfterMinutes, 60, r.EmployeeID, ct);
            var syncMinutes = await settings.GetIntAsync(SettingKeys.SyncRetryIntervalMinutes, 15, r.EmployeeID, ct);
            var gapFactor = (double)await settings.GetDecimalAsync(SettingKeys.GpsGapFactor, 3m, r.EmployeeID, ct);
            var lastContact = new[] { r.LastServerContactUtc, r.LastHeartbeatUtc, r.DeviceLastSeenUtc }.Where(x => x is not null).Max();
            // Enterprise security monitoring (design §3) replaces DeviceOfflineTooLong / GpsNotUpdating with ConnectivityGap /
            // GpsGapDuringDuty for the same condition (one alert per condition, never both).
            var security = await settings.GetBoolAsync(SettingKeys.SecurityAlertEnabled, true, r.EmployeeID, ct);
            var gapMinutes = security ? Math.Clamp(await settings.GetIntAsync(SettingKeys.ConnectivityGapAlertMinutes, 30, r.EmployeeID, ct), 1, 1440) : offlineMinutes;

            if (lastContact is null || (now - lastContact.Value).TotalMinutes > gapMinutes)
            {
                if (security)
                {
                    var minutes = lastContact is null ? (double?)null : Math.Round((now - lastContact.Value).TotalMinutes);
                    var a = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.ConnectivityGap, AlertSeverity.Warning, $"ConnectivityGap:emp:{r.EmployeeID}:{today}",
                        ConnectivityEventTypes.LossDisplayText,
                        $"{r.FullName}: no request from the phone for {(minutes is null ? "the whole duty so far" : minutes + " min")} while on duty. {ConnectivityEventTypes.LossDisplayText}.",
                        r.EmployeeID, r.DeviceID, r.DepartmentID, details: SecurityAlertNature.ServerObservedGap + " (cause not confirmed)", ct: ct);
                    if (a.IsNew) await NotifyNewSecurityAlertAsync(cn, r.EmployeeID, a.AlertID, ConnectivityEventTypes.LossDisplayText, $"{r.FullName}: {ConnectivityEventTypes.LossDisplayText}.", ct);
                }
                else
                    await OpsWriter.RaiseAlertAsync(cn, null, AlertType.DeviceOfflineTooLong, AlertSeverity.Warning, $"DeviceOffline:emp:{r.EmployeeID}:{today}",
                        "Device offline during duty", $"{r.FullName}: no contact from the phone for more than {offlineMinutes} min while on duty.",
                        r.EmployeeID, r.DeviceID, r.DepartmentID, ct: ct);
                raised++;
            }
            else
            {
                // Points arrive in batches every SyncRetryIntervalMinutes, so a fix is only "not updating" beyond interval×gap + one sync cycle.
                var maxAge = TimeSpan.FromSeconds(interval * gapFactor) + TimeSpan.FromMinutes(syncMinutes);
                if (security)
                {
                    var gpsGap = TimeSpan.FromMinutes(Math.Clamp(await settings.GetIntAsync(SettingKeys.GPSGapAlertMinutes, 15, r.EmployeeID, ct), 1, 1440));
                    if (gpsGap > maxAge) maxAge = gpsGap;
                }
                if (r.LastFixUtc is null || now - r.LastFixUtc.Value > maxAge)
                {
                    if (security)
                    {
                        var deviceReported = r.LastEventType is (byte)TrackingEventType.GpsUnavailable or (byte)TrackingEventType.PermissionDenied or (byte)TrackingEventType.LocationServicesOff;
                        var a = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.GpsGapDuringDuty, AlertSeverity.Warning, $"GpsGapDuringDuty:emp:{r.EmployeeID}:{today}",
                            "No location received during duty",
                            $"{r.FullName}: the phone is in contact but no location fix newer than {maxAge.TotalMinutes:0} min was stored. Cause not confirmed.",
                            r.EmployeeID, r.DeviceID, r.DepartmentID,
                            details: deviceReported ? SecurityAlertNature.DeviceReportedLocationFailure : SecurityAlertNature.ServerObservedGap + " (location data)", ct: ct);
                        if (a.IsNew) await NotifyNewSecurityAlertAsync(cn, r.EmployeeID, a.AlertID, "No location received during duty", $"{r.FullName}: no location received during duty.", ct);
                    }
                    else
                        await OpsWriter.RaiseAlertAsync(cn, null, AlertType.GpsNotUpdating, AlertSeverity.Warning, $"GpsNotUpdating:emp:{r.EmployeeID}:{today}",
                            "GPS not updating", $"{r.FullName}: the phone is in contact but no GPS fix newer than {maxAge.TotalMinutes:0} min was received.",
                            r.EmployeeID, r.DeviceID, r.DepartmentID, ct: ct);
                    raised++;
                }
            }

            if (r.DeviceBattery is { } b && b <= _o.LowBatteryPercent && r.DeviceCharging != true && r.LastHeartbeatUtc > now.AddHours(-1))
            {
                await OpsWriter.RaiseAlertAsync(cn, null, AlertType.LowBattery, AlertSeverity.Info, $"LowBattery:emp:{r.EmployeeID}:{today}",
                    "Low battery during duty", $"{r.FullName}: battery at {b}% and not charging.", r.EmployeeID, r.DeviceID, r.DepartmentID, ct: ct);
                raised++;
            }
            var permissionOff = r.LastHeartbeatUtc > now.AddHours(-2) &&
                                (r.LocationPermissionGranted == false || r.BackgroundLocationGranted == false || r.LocationServicesEnabled == false);
            if (permissionOff || r.LastEventType is (byte)TrackingEventType.PermissionDenied or (byte)TrackingEventType.LocationServicesOff)
            {
                await OpsWriter.RaiseAlertAsync(cn, null, AlertType.GpsPermissionDisabled, AlertSeverity.High, $"GpsPermission:emp:{r.EmployeeID}:{today}",
                    "Location permission or GPS disabled", $"{r.FullName}: location permission/background location/location services are off on the phone.",
                    r.EmployeeID, r.DeviceID, r.DepartmentID, ct: ct);
                raised++;
            }
        }
        return raised;
    }

    public async Task<int> MissingAttendanceAsync(CancellationToken ct)
    {
        var nowLocal = clock.ToLocal(clock.UtcNow);
        var days = _o.WorkingDays.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!days.Any(d => nowLocal.DayOfWeek.ToString().StartsWith(d, StringComparison.OrdinalIgnoreCase))) return 0;
        if (nowLocal.TimeOfDay < BusinessTime.ParseTime(_o.MissingAttendanceAfterLocal, new TimeSpan(11, 0, 0))) return 0;
        using var cn = await factory.OpenAsync(ct);
        var missing = (await cn.QueryAsync<(int EmployeeID, string FullName, int? DepartmentID)>(new CommandDefinition("""
            SELECT e.EmployeeID, e.FullName, e.DepartmentID FROM dbo.AppEmployee AS e
            JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID AND c.IsMobileUser = 1
            WHERE e.IsActive = 1 AND e.IsFieldEmployee = 1
              AND EXISTS (SELECT 1 FROM dbo.AppDeviceRegistration AS d WHERE d.EmployeeID = e.EmployeeID AND d.Status = 1)
              AND NOT EXISTS (SELECT 1 FROM dbo.AppAttendance AS a WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @today AND a.AttendanceType = 1)
            """, new { today = nowLocal.Date }, cancellationToken: ct))).ToList();
        foreach (var m in missing)
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.MissingAttendance, AlertSeverity.Info, $"MissingAttendance:emp:{m.EmployeeID}:{nowLocal:yyyyMMdd}",
                "Attendance not marked", $"{m.FullName} has not checked in today (as of {nowLocal:HH:mm}). Data may still be pending on the phone.",
                m.EmployeeID, null, m.DepartmentID, ct: ct);
        return missing.Count;
    }

    public async Task<int> MissedVisitsAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var missed = (await cn.QueryAsync<(Guid AssignmentID, int AssignedEmployeeID, int AssignedByEmployeeID, string PartyName, DateTime PlannedDateLocal, int? DepartmentID)>(new CommandDefinition("""
            UPDATE a SET Status = 6, StatusReason = N'Not started on the planned date', UpdatedUtc = SYSUTCDATETIME()
            OUTPUT inserted.AssignmentID, inserted.AssignedEmployeeID, inserted.AssignedByEmployeeID, inserted.PartyName, inserted.PlannedDateLocal, e.DepartmentID
            FROM dbo.AppVisitAssignment AS a WITH (READPAST, ROWLOCK)
            JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.AssignedEmployeeID
            WHERE a.Status = 1 AND a.VisitID IS NULL AND a.PlannedDateLocal < @today
            """, new { today = clock.TodayLocal() }, cancellationToken: ct))).ToList();
        foreach (var m in missed)
        {
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.PlannedVisitMissed, AlertSeverity.Warning, $"PlannedVisitMissed:{m.AssignmentID:N}",
                "Planned visit missed", $"Planned visit to {m.PartyName} on {m.PlannedDateLocal:dd-MMM-yyyy} was not started.", m.AssignedEmployeeID, null, m.DepartmentID, ct: ct);
            await OpsWriter.NotifyAsync(cn, null, m.AssignedByEmployeeID, "Planned visit missed", $"{m.PartyName} ({m.PlannedDateLocal:dd-MMM-yyyy}) was not started.", "VisitPlan", ct: ct);
        }
        return missed.Count;
    }

    public async Task<int> OpenVisitsAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var open = (await cn.QueryAsync<(Guid VisitID, int EmployeeID, string PartyName, DateTime DeviceCheckInUtc, int? DepartmentID)>(new CommandDefinition("""
            SELECT v.VisitID, v.EmployeeID, v.PartyName, v.DeviceCheckInUtc, e.DepartmentID
            FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
            WHERE v.Status = 2 AND v.DeviceCheckInUtc IS NOT NULL
            """, cancellationToken: ct))).ToList();
        var now = clock.UtcNow;
        var n = 0;
        foreach (var v in open)
        {
            var maxHours = await settings.GetIntAsync(SettingKeys.VisitMaxOpenHours, 10, v.EmployeeID, ct);
            if ((now - v.DeviceCheckInUtc).TotalHours <= maxHours) continue;
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.VisitNotCheckedOut, AlertSeverity.Warning, $"VisitNotCheckedOut:{v.VisitID:N}",
                "Visit not checked out", $"Visit to {v.PartyName} has been open for more than {maxHours} h.", v.EmployeeID, null, v.DepartmentID, OwnerType.Visit, v.VisitID, ct: ct);
            n++;
        }
        return n;
    }

    public async Task<int> SyncBacklogAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var now = clock.UtcNow;
        var rows = (await cn.QueryAsync<(Guid DeviceID, int EmployeeID, string FullName, int? DepartmentID, int? PendingTransactions, int? PendingGpsPoints, int? PendingEvidence, DateTime? LastSuccessfulSyncUtc)>(new CommandDefinition("""
            SELECT d.DeviceID, d.EmployeeID, e.FullName, e.DepartmentID, d.PendingTransactions, d.PendingGpsPoints, d.PendingEvidence, d.LastSuccessfulSyncUtc
            FROM dbo.AppDeviceRegistration AS d JOIN dbo.AppEmployee AS e ON e.EmployeeID = d.EmployeeID
            WHERE d.Status = 1 AND e.IsActive = 1 AND d.LastHeartbeatUtc > @since
              AND (ISNULL(d.PendingTransactions, 0) + ISNULL(d.PendingEvidence, 0) >= @tx OR ISNULL(d.PendingGpsPoints, 0) >= @gps
                   OR (d.LastSuccessfulSyncUtc IS NOT NULL AND d.LastSuccessfulSyncUtc < @stale AND ISNULL(d.PendingTransactions, 0) + ISNULL(d.PendingEvidence, 0) > 0))
            """, new { since = now.AddHours(-24), tx = _o.SyncBacklogTransactions, gps = _o.SyncBacklogGpsPoints, stale = now.AddHours(-_o.SyncStaleHours) },
            cancellationToken: ct))).ToList();
        foreach (var r in rows)
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.SyncBacklog, AlertSeverity.Warning, $"SyncBacklog:dev:{r.DeviceID:N}", "Synchronisation backlog",
                $"{r.FullName}: {r.PendingTransactions ?? 0} transactions, {r.PendingEvidence ?? 0} files and {r.PendingGpsPoints ?? 0} GPS points pending on the phone " +
                $"(last successful sync {(r.LastSuccessfulSyncUtc is null ? "never" : r.LastSuccessfulSyncUtc.Value.ToString("yyyy-MM-dd HH:mm") + " UTC")}).",
                r.EmployeeID, r.DeviceID, r.DepartmentID, ct: ct);
        return rows.Count;
    }

    public async Task<int> MissingEvidenceAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<(byte OwnerType, Guid OwnerID, int EmployeeID, int Missing, DateTime FirstDeclaredUtc, int? DepartmentID)>(new CommandDefinition("""
            SELECT ev.OwnerType, ev.OwnerID, ev.EmployeeID, COUNT(*) AS Missing, MIN(ev.DeclaredUtc) AS FirstDeclaredUtc, MAX(e.DepartmentID) AS DepartmentID
            FROM dbo.AppEvidence AS ev JOIN dbo.AppEmployee AS e ON e.EmployeeID = ev.EmployeeID
            WHERE ev.ReceivedUtc IS NULL AND ev.DeclaredUtc < @cutoff AND ev.RetentionStatus = 0
            GROUP BY ev.OwnerType, ev.OwnerID, ev.EmployeeID
            """, new { cutoff = clock.UtcNow.AddHours(-_o.MissingEvidenceHours) }, cancellationToken: ct))).ToList();
        foreach (var r in rows)
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.FailedEvidenceUpload, AlertSeverity.Warning, $"FailedEvidenceUpload:{r.OwnerType}:{r.OwnerID:N}",
                "Evidence not uploaded", $"{r.Missing} evidence file(s) declared {r.FirstDeclaredUtc:yyyy-MM-dd HH:mm} UTC have not been uploaded.",
                r.EmployeeID, null, r.DepartmentID, (OwnerType)r.OwnerType, r.OwnerID, ct: ct);
        return rows.Count;
    }

    // ------------------------------------------------------------------ enterprise security / leave monitoring (design §3, §4)
    private async Task NotifyNewSecurityAlertAsync(IDbConnection cn, int employeeId, long alertId, string title, string body, CancellationToken ct)
    {
        try
        {
            await DeviceSecurity.SecurityNotifier.NotifySupervisorsAsync(cn, settings, employeeId, title, body, ct);
            await DeviceSecurity.SecurityNotifier.QueueEmailAsync(cn, settings, "[Orient] " + title, body + "\n\nThis is an automated flag for review, not a finding of misconduct.", alertId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Could not notify supervisors about alert {AlertId}", alertId); }
    }

    /// <summary>Device-reported PermissionRevoked/PermissionDenied (AppGPSIntegrityEvent, Source D) during an open duty in the last 24 h ⇒ LocationPermissionRevoked.</summary>
    public async Task<int> LocationPermissionRevokedAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<(int EmployeeID, string FullName, int? DepartmentID, Guid? DeviceID, DateTime LastUtc, int Events)>(new CommandDefinition("""
            SELECT g.EmployeeID, e.FullName, e.DepartmentID, MAX(g.DeviceID) AS DeviceID, MAX(ISNULL(g.DeviceTimeUtc, g.ServerReceivedUtc)) AS LastUtc, COUNT(*) AS Events
            FROM dbo.AppGPSIntegrityEvent AS g JOIN dbo.AppEmployee AS e ON e.EmployeeID = g.EmployeeID AND e.IsActive = 1
            WHERE g.Source = 'D' AND g.EventType IN ('PermissionRevoked', 'PermissionDenied') AND g.ServerReceivedUtc > @since
              AND EXISTS (SELECT 1 FROM dbo.AppDutySession AS d WHERE d.EmployeeID = g.EmployeeID AND d.Status = 1)
            GROUP BY g.EmployeeID, e.FullName, e.DepartmentID
            """, new { since = clock.UtcNow.AddHours(-24) }, cancellationToken: ct))).ToList();
        var today = clock.TodayLocal().ToString("yyyyMMdd");
        foreach (var r in rows)
        {
            if (!await settings.GetBoolAsync(SettingKeys.SecurityAlertEnabled, true, r.EmployeeID, ct)) continue;
            var a = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.LocationPermissionRevoked, AlertSeverity.High, $"LocationPermissionRevoked:emp:{r.EmployeeID}:{today}",
                "Location permission changed during duty", $"{r.FullName}: the phone reported that location permission was revoked or denied ({r.Events} event(s), last {r.LastUtc:yyyy-MM-dd HH:mm} UTC).",
                r.EmployeeID, r.DeviceID, r.DepartmentID, details: SecurityAlertNature.DeviceReportedPermissionChange, ct: ct);
            if (a.IsNew) await NotifyNewSecurityAlertAsync(cn, r.EmployeeID, a.AlertID, "Location permission changed during duty", $"{r.FullName}: location permission was revoked on the phone.", ct);
        }
        return rows.Count;
    }

    /// <summary>Device-reported integrity events with RiskLevel ≥ MockLocationRiskThreshold in the last 24 h ⇒ SuspiciousLocationJump (indicator, not proof).</summary>
    public async Task<int> DeviceReportedLocationRiskAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var threshold = Math.Clamp(await settings.GetIntAsync(SettingKeys.MockLocationRiskThreshold, 3, null, ct), 3, 5);
        var rows = (await cn.QueryAsync<(int EmployeeID, string FullName, int? DepartmentID, Guid? DeviceID, byte MaxRisk, string? Reasons)>(new CommandDefinition("""
            SELECT g.EmployeeID, e.FullName, e.DepartmentID, MAX(g.DeviceID) AS DeviceID, MAX(g.RiskLevel) AS MaxRisk, MAX(g.ReasonCodes) AS Reasons
            FROM dbo.AppGPSIntegrityEvent AS g JOIN dbo.AppEmployee AS e ON e.EmployeeID = g.EmployeeID AND e.IsActive = 1
            WHERE g.Source = 'D' AND g.RiskLevel >= @threshold AND g.ServerReceivedUtc > @since
            GROUP BY g.EmployeeID, e.FullName, e.DepartmentID
            """, new { threshold = (byte)threshold, since = clock.UtcNow.AddHours(-24) }, cancellationToken: ct))).ToList();
        var today = clock.TodayLocal().ToString("yyyyMMdd");
        foreach (var r in rows)
        {
            if (!await settings.GetBoolAsync(SettingKeys.SecurityAlertEnabled, true, r.EmployeeID, ct)) continue;
            var a = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.SuspiciousLocationJump, AlertSeverity.Warning, $"SuspiciousLocation:emp:{r.EmployeeID}:{today}",
                "Location data needs review", $"{r.FullName}: the phone reported location integrity indicators (risk {(LocationIntegrityRisk)r.MaxRisk}). Indicators are not proof.",
                r.EmployeeID, r.DeviceID, r.DepartmentID, details: SecurityAlertNature.SuspectedManipulation + $" (device-reported: {r.Reasons})", ct: ct);
            if (a.IsNew) await NotifyNewSecurityAlertAsync(cn, r.EmployeeID, a.AlertID, "Location data needs review", $"{r.FullName}: location data needs review.", ct);
        }
        return rows.Count;
    }

    /// <summary>Leave requests pending (or awaiting clarification) longer than LeavePendingAlertHours ⇒ LeavePendingTooLong + notification to the current approver.</summary>
    public async Task<int> LeavePendingAsync(CancellationToken ct)
    {
        var hours = Math.Clamp(await settings.GetIntAsync(SettingKeys.LeavePendingAlertHours, 48, null, ct), 1, 720);
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<(Guid LeaveRequestID, int EmployeeID, string FullName, int? DepartmentAtSubmit, int? ManagerAtSubmit, byte CurrentLevel, DateTime ServerReceivedUtc, DateTime FromDateLocal)>(
            new CommandDefinition("""
                SELECT r.LeaveRequestID, r.EmployeeID, e.FullName, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel, r.ServerReceivedUtc, r.FromDateLocal
                FROM dbo.AppLeaveRequest AS r JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.EmployeeID
                WHERE r.Status = 2 AND r.ServerReceivedUtc < @cutoff
                """, new { cutoff = clock.UtcNow.AddHours(-hours) }, cancellationToken: ct))).ToList();
        foreach (var r in rows)
        {
            var a = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.LeavePendingTooLong, AlertSeverity.Info, $"LeavePendingTooLong:{r.LeaveRequestID:N}",
                "Leave request pending too long", $"Leave of {r.FullName} from {r.FromDateLocal:dd-MMM-yyyy} has been pending for more than {hours} h (level {r.CurrentLevel}).",
                r.EmployeeID, null, r.DepartmentAtSubmit, ct: ct);
            if (!a.IsNew) continue;
            var approver = await Leave.LeaveService.ResolveApproverAsync(cn, null, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel, ct);
            if (approver is { } ap)
                await OpsWriter.NotifyAsync(cn, null, ap, "Leave request waiting for you", $"{r.FullName}: leave from {r.FromDateLocal:dd-MMM-yyyy} is still pending.", "Leave",
                    null, r.LeaveRequestID, ct);
        }
        return rows.Count;
    }
}