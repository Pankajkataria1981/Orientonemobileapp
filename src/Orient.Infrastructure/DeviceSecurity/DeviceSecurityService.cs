using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.DeviceSecurity;

/// <summary>
/// Device security, connectivity and GPS-integrity events, device-side audit events, security status and security alerts
/// (design §2, §3). Every event is idempotent on its client EventId with a per-item outcome (accepted / duplicate / rejected);
/// the employee and device always come from the actor. Connectivity loss is never labelled as deliberate
/// (<see cref="ConnectivityEventTypes.LossDisplayText"/>); device indicators are indicators only.
/// Actor: <see cref="CallerContext"/> (mobile session for ingestion; portal actors may list/resolve alerts).
/// </summary>
public sealed class DeviceSecurityService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IAuditEventWriter audit,
    IPermissionResolver resolver, ILogger<DeviceSecurityService> logger)
{
    public const int MaxItemsPerUpload = 500;

    /// <summary>AlertTypes shown on the security alerts endpoint.</summary>
    public static readonly IReadOnlyList<AlertType> SecurityAlertTypes = new[]
    {
        AlertType.DeviceOfflineTooLong, AlertType.GpsPermissionDisabled, AlertType.MockLocation, AlertType.DeviceIntegrity, AlertType.ConnectivityGap,
        AlertType.GpsGapDuringDuty, AlertType.LocationPermissionRevoked, AlertType.SuspiciousLocationJump, AlertType.SalarySlipAccessFailure, AlertType.PermissionEscalation
    };

    private static EventIngestItemResult Rejected(Guid id, string message, string code = ErrorCodes.ValidationFailed) =>
        new() { EventId = id, Outcome = IngestOutcomes.Rejected, Code = code, Message = message };

    private static EventIngestResponse Summarise(List<EventIngestItemResult> items, DateTime now) => new()
    {
        Items = items, Accepted = items.Count(i => i.Outcome == IngestOutcomes.Accepted), Duplicates = items.Count(i => i.Outcome == IngestOutcomes.Duplicate),
        Rejected = items.Count(i => i.Outcome == IngestOutcomes.Rejected), ServerTimeUtc = now
    };

    private static string? CheckTime(DateTime t, DateTime now) =>
        t == default ? "deviceTimeUtc is required." : t > now.AddDays(1) ? "deviceTimeUtc is in the future." : t < now.AddDays(-120) ? "deviceTimeUtc is older than 120 days." : null;

    /// <summary>Insert-if-absent on the client EventID; returns the outcome (another employee's id ⇒ rejected CONFLICT).</summary>
    private static async Task<EventIngestItemResult> InsertAsync(IDbConnection cn, string table, Guid id, int employeeId, string insertSql, object args, CancellationToken ct)
    {
        var owner = await cn.ExecuteScalarAsync<int?>(new CommandDefinition($"SELECT EmployeeID FROM dbo.{table} WHERE EventID = @id", new { id }, cancellationToken: ct));
        if (owner is not null)
            return owner == employeeId ? new EventIngestItemResult { EventId = id, Outcome = IngestOutcomes.Duplicate }
                                       : Rejected(id, "This event id belongs to another employee.", ErrorCodes.Conflict);
        try
        {
            await cn.ExecuteAsync(new CommandDefinition(insertSql, args, cancellationToken: ct));
            return new EventIngestItemResult { EventId = id, Outcome = IngestOutcomes.Accepted };
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex))
        {
            return new EventIngestItemResult { EventId = id, Outcome = IngestOutcomes.Duplicate };
        }
    }

    // ------------------------------------------------------------------ device-events
    public async Task<EventIngestResponse> IngestDeviceEventsAsync(CallerContext caller, DeviceEventsRequest req, CancellationToken ct)
    {
        var connectivity = req?.Connectivity ?? Array.Empty<ConnectivityEventDto>();
        var gps = req?.GpsIntegrity ?? Array.Empty<GpsIntegrityEventDto>();
        var device = req?.Device ?? Array.Empty<DeviceSecurityEventDto>();
        if (connectivity.Count + gps.Count + device.Count > MaxItemsPerUpload) throw OrientApiException.Validation("items", $"At most {MaxItemsPerUpload} events per upload.");
        var now = clock.UtcNow;
        Guid? dev = caller.IsMobileSession() ? caller.DeviceId : null;
        var items = new List<EventIngestItemResult>();
        using var cn = await factory.OpenAsync(ct);

        foreach (var e in connectivity.Where(x => x is not null))
        {
            if (e.EventId == Guid.Empty) { items.Add(Rejected(e.EventId, "eventId is required.")); continue; }
            if (!ConnectivityEventTypes.All.Contains(e.EventType)) { items.Add(Rejected(e.EventId, "Unknown connectivity event type.")); continue; }
            if (CheckTime(e.DeviceTimeUtc, now) is { } tErr) { items.Add(Rejected(e.EventId, tErr)); continue; }
            if (e.SyncPendingCount is < 0) { items.Add(Rejected(e.EventId, "syncPendingCount must not be negative.")); continue; }
            items.Add(await InsertAsync(cn, "AppConnectivityEvent", e.EventId, caller.EmployeeId, """
                INSERT dbo.AppConnectivityEvent (EventID, EmployeeID, DeviceID, DutySessionID, EventType, NetworkType, InternetAvailable, SyncPendingCount, Diagnostic,
                                                 DeviceTimeUtc, BatteryPercent, AppVersion)
                VALUES (@id, @emp, @dev, @duty, @type, @network, @internet, @pending, @diag, @time, @battery, @app)
                """, new
            {
                id = e.EventId, emp = caller.EmployeeId, dev, duty = e.DutySessionId, type = Db.Ansi(e.EventType, 40), network = Db.Ansi(Db.Truncate(e.NetworkType, 20), 20),
                internet = e.InternetAvailable, pending = e.SyncPendingCount, diag = Db.Truncate(e.Diagnostic, 500), time = e.DeviceTimeUtc, battery = Db.Battery(e.BatteryPercent),
                app = Db.Ansi(Db.Truncate(e.AppVersion ?? caller.AppVersion, 30), 30)
            }, ct));
        }

        foreach (var e in gps.Where(x => x is not null))
        {
            if (e.EventId == Guid.Empty) { items.Add(Rejected(e.EventId, "eventId is required.")); continue; }
            if (!GpsIntegrityEventTypes.All.Contains(e.EventType)) { items.Add(Rejected(e.EventId, "Unknown GPS integrity event type.")); continue; }
            if (!Enum.IsDefined(e.Cause)) { items.Add(Rejected(e.EventId, "Unknown cause.")); continue; }
            if (CheckTime(e.DeviceTimeUtc, now) is { } tErr) { items.Add(Rejected(e.EventId, tErr)); continue; }
            if ((e.Latitude is null) != (e.Longitude is null) || e.Latitude is < -90 or > 90 || e.Longitude is < -180 or > 180 || e.AccuracyMeters is < 0
                || (e.Latitude is 0 && e.Longitude is 0))
            { items.Add(Rejected(e.EventId, "Coordinates must be a real fix (both or none, valid range).")); continue; }
            if (e.RiskLevel is { } r && !Enum.IsDefined(r)) { items.Add(Rejected(e.EventId, "riskLevel must be 1-5.")); continue; }
            items.Add(await InsertAsync(cn, "AppGPSIntegrityEvent", e.EventId, caller.EmployeeId, """
                INSERT dbo.AppGPSIntegrityEvent (EventID, EmployeeID, DeviceID, DutySessionID, EventType, Cause, Latitude, Longitude, Accuracy, RiskLevel, ReasonCodes, Source,
                                                 DeviceTimeUtc, BatteryPercent, AppVersion)
                VALUES (@id, @emp, @dev, @duty, @type, @cause, @lat, @lon, @acc, @risk, @reasons, 'D', @time, @battery, @app)
                """, new
            {
                id = e.EventId, emp = caller.EmployeeId, dev, duty = e.DutySessionId, type = Db.Ansi(e.EventType, 40), cause = Db.Ansi(e.Cause.ToString(), 20),
                lat = Db.Coord(e.Latitude), lon = Db.Coord(e.Longitude), acc = Db.Measure(e.AccuracyMeters, 9_999_999.99m), risk = (byte)(e.RiskLevel ?? LocationIntegrityRisk.Normal),
                reasons = Db.Ansi(Db.Truncate(e.ReasonCodes, 200), 200), time = e.DeviceTimeUtc, battery = Db.Battery(e.BatteryPercent),
                app = Db.Ansi(Db.Truncate(e.AppVersion ?? caller.AppVersion, 30), 30)
            }, ct));
        }

        var integrityRequired = await settings.GetBoolAsync(SettingKeys.DeviceIntegrityRequired, false, caller.EmployeeId, ct);
        foreach (var e in device.Where(x => x is not null))
        {
            if (e.EventId == Guid.Empty) { items.Add(Rejected(e.EventId, "eventId is required.")); continue; }
            if (!DeviceSecurityEventTypes.All.Contains(e.EventType)) { items.Add(Rejected(e.EventId, "Unknown device security event type.")); continue; }
            if (!Enum.IsDefined(e.Severity)) { items.Add(Rejected(e.EventId, "severity must be 1-4.")); continue; }
            if (CheckTime(e.DeviceTimeUtc, now) is { } tErr) { items.Add(Rejected(e.EventId, tErr)); continue; }
            var result = await InsertAsync(cn, "AppDeviceSecurityEvent", e.EventId, caller.EmployeeId, """
                INSERT dbo.AppDeviceSecurityEvent (EventID, EmployeeID, DeviceID, DutySessionID, EventType, Details, Severity, DeviceTimeUtc, BatteryPercent, AppVersion)
                VALUES (@id, @emp, @dev, @duty, @type, @details, @severity, @time, @battery, @app)
                """, new
            {
                id = e.EventId, emp = caller.EmployeeId, dev, duty = e.DutySessionId, type = Db.Ansi(e.EventType, 40), details = Db.Truncate(e.Details, 1000),
                severity = (byte)e.Severity, time = e.DeviceTimeUtc, battery = Db.Battery(e.BatteryPercent), app = Db.Ansi(Db.Truncate(e.AppVersion ?? caller.AppVersion, 30), 30)
            }, ct);
            items.Add(result);
            if (result.Outcome == IngestOutcomes.Accepted && integrityRequired
                && e.EventType is DeviceSecurityEventTypes.RootIndicator or DeviceSecurityEventTypes.AppTampered or DeviceSecurityEventTypes.IntegrityCheckFailed
                    or DeviceSecurityEventTypes.DebuggerAttached)
                await OpsWriter.RaiseAlertAsync(cn, null, AlertType.DeviceIntegrity, AlertSeverity.High, $"DeviceIntegrity:dev:{dev:N}:{clock.TodayLocal():yyyyMMdd}",
                    "Device integrity indicator", $"The phone reported an integrity indicator ({e.EventType}). Indicators are not proof of tampering.",
                    caller.EmployeeId, dev, caller.DepartmentId, details: SecurityAlertNature.SuspectedManipulation + " (device-reported indicator only)", ct: ct);
        }
        return Summarise(items, now);
    }

    // ------------------------------------------------------------------ audit-events
    private static readonly string[] ClientCategories = { AuditEventCategory.Device, AuditEventCategory.Business, AuditEventCategory.Security };

    public async Task<EventIngestResponse> IngestAuditEventsAsync(CallerContext caller, AuditEventsRequest req, CancellationToken ct)
    {
        var events = req?.Events ?? Array.Empty<AuditEventDto>();
        if (events.Count > MaxItemsPerUpload) throw OrientApiException.Validation("events", $"At most {MaxItemsPerUpload} events per upload.");
        var now = clock.UtcNow;
        var items = new List<EventIngestItemResult>();
        using var cn = await factory.OpenAsync(ct);
        foreach (var e in events.Where(x => x is not null))
        {
            if (e.EventId == Guid.Empty) { items.Add(Rejected(e.EventId, "eventId is required.")); continue; }
            if (string.IsNullOrWhiteSpace(e.ModuleName) || e.ModuleName.Length > 30 || string.IsNullOrWhiteSpace(e.ActionName) || e.ActionName.Length > 60)
            { items.Add(Rejected(e.EventId, "moduleName (≤ 30) and actionName (≤ 60) are required.")); continue; }
            if (!ClientCategories.Contains(e.EventCategory)) { items.Add(Rejected(e.EventId, "eventCategory must be Device, Business or Security.")); continue; }
            if (!AuditEventResult.IsValid(e.EventResult)) { items.Add(Rejected(e.EventId, "eventResult must be Success, Failure or Denied.")); continue; }
            if (!Enum.IsDefined(e.EventSeverity)) { items.Add(Rejected(e.EventId, "eventSeverity must be 1-4.")); continue; }
            if (CheckTime(e.DeviceEventTimeUtc, now) is { } tErr) { items.Add(Rejected(e.EventId, tErr)); continue; }
            if ((e.AdditionalMetadata?.Length ?? 0) > 8000) { items.Add(Rejected(e.EventId, "additionalMetadata is too large (≤ 8000).")); continue; }
            try
            {
                var w = await audit.WriteAsync(new AuditEventEntry
                {
                    EventUuid = e.EventId, EmployeeId = caller.EmployeeId, EmployeeCode = string.IsNullOrEmpty(caller.EmployeeCode) ? null : caller.EmployeeCode,
                    DeviceId = caller.IsMobileSession() ? caller.DeviceId : null, SessionId = e.SessionId ?? (caller.SessionId == Guid.Empty ? null : caller.SessionId),
                    Module = e.ModuleName.Trim(), Action = e.ActionName.Trim(), EntityType = Db.Truncate(e.EntityType, 50), EntityId = Db.Truncate(e.EntityId, 100),
                    Category = e.EventCategory, Severity = e.EventSeverity, Result = e.EventResult, DeviceEventTimeUtc = e.DeviceEventTimeUtc,
                    OfflineEventFlag = e.OfflineEventFlag, GpsLatitude = e.Latitude, GpsLongitude = e.Longitude, GpsAccuracy = e.AccuracyMeters,
                    Metadata = string.IsNullOrWhiteSpace(e.AdditionalMetadata) ? null : e.AdditionalMetadata, CorrelationId = e.CorrelationId ?? caller.CorrelationId,
                    IpAddress = caller.IpAddress, ApplicationVersion = e.AppVersion ?? caller.AppVersion, OperatingSystemVersion = e.OsVersion
                }, cn, null, ct);
                if (w.Duplicate)
                {
                    var owner = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT EmployeeID FROM dbo.AppAuditEvent WHERE AuditEventID = @id",
                        new { id = w.AuditEventId }, cancellationToken: ct));
                    items.Add(owner is null || owner == caller.EmployeeId ? new EventIngestItemResult { EventId = e.EventId, Outcome = IngestOutcomes.Duplicate }
                        : Rejected(e.EventId, "This event id belongs to another employee.", ErrorCodes.Conflict));
                }
                else items.Add(new EventIngestItemResult { EventId = e.EventId, Outcome = IngestOutcomes.Accepted });
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is >= 50220 and <= 50224)
            {
                items.Add(Rejected(e.EventId, "The event was rejected by the audit store (invalid values)."));
            }
        }
        return Summarise(items, now);
    }

    // ------------------------------------------------------------------ status
    public async Task<SecurityStatusResponse> StatusAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var status = caller.IsMobileSession()
            ? await cn.ExecuteScalarAsync<byte?>(new CommandDefinition("SELECT Status FROM dbo.AppDeviceRegistration WHERE DeviceID = @d AND EmployeeID = @e",
                new { d = caller.DeviceId, e = caller.EmployeeId }, cancellationToken: ct)) : null;
        var access = await resolver.GetAsync(caller.EmployeeId, ct);
        return new SecurityStatusResponse
        {
            GpsIntegrityCheckEnabled = await settings.GetBoolAsync(SettingKeys.GPSIntegrityCheckEnabled, true, caller.EmployeeId, ct),
            DetectMockLocation = await settings.GetBoolAsync(SettingKeys.DetectMockLocation, true, caller.EmployeeId, ct),
            DetectConnectivityLoss = await settings.GetBoolAsync(SettingKeys.DetectConnectivityLoss, true, caller.EmployeeId, ct),
            LocationAccuracyThreshold = await settings.GetIntAsync(SettingKeys.LocationAccuracyThreshold, 100, caller.EmployeeId, ct),
            DeviceIntegrityCheckEnabled = await settings.GetBoolAsync(SettingKeys.DeviceIntegrityCheckEnabled, true, caller.EmployeeId, ct),
            DeviceIntegrityRequired = await settings.GetBoolAsync(SettingKeys.DeviceIntegrityRequired, false, caller.EmployeeId, ct),
            DeviceStatus = status is null ? DeviceStatus.Revoked : (DeviceStatus)status.Value, AccessVersion = access.AccessVersion, ServerTimeUtc = clock.UtcNow
        };
    }

    // ------------------------------------------------------------------ alerts
    private sealed class AlertRow
    {
        public long AlertID { get; set; }
        public short AlertType { get; set; }
        public byte Severity { get; set; }
        public byte Status { get; set; }
        public string Title { get; set; } = "";
        public string? Message { get; set; }
        public string? Details { get; set; }
        public int? EmployeeID { get; set; }
        public string? EmployeeCode { get; set; }
        public string? FullName { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public int OccurrenceCount { get; set; }
    }

    /// <summary>Security alerts about employees in the caller's scope (never about the caller: M-04). security.alerts.</summary>
    public async Task<IReadOnlyList<SecurityAlertDto>> AlertsAsync(CallerContext caller, bool openOnly, int? employeeId, int take, CancellationToken ct)
    {
        if (!caller.Has(Permissions.SecurityAlerts)) throw OrientApiException.Forbidden("Permission security.alerts is required.");
        using var cn = await factory.OpenAsync(ct);
        var types = SecurityAlertTypes.Select(t => (short)t).ToList();
        var rows = await cn.QueryAsync<AlertRow>(new CommandDefinition("""
            SELECT TOP (@take) a.AlertID, a.AlertType, a.Severity, a.Status, a.Title, a.Message, a.Details, a.EmployeeID, e.EmployeeCode, e.FullName,
                   a.FirstSeenUtc, a.LastSeenUtc, a.OccurrenceCount
            FROM dbo.AppAlert AS a LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
            WHERE a.AlertType IN @types AND (@openOnly = 0 OR a.Status IN (1, 2)) AND (@employeeId IS NULL OR a.EmployeeID = @employeeId)
              AND ((a.EmployeeID IS NOT NULL AND a.EmployeeID <> @me AND a.EmployeeID IN (SELECT x.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS x))
                   OR (a.EmployeeID IS NULL AND @scope = 'all'))
            ORDER BY a.LastSeenUtc DESC
            """, new { take = Math.Clamp(take, 1, 500), types, openOnly, employeeId, me = caller.EmployeeId, scope = Db.Ansi(caller.DataScope, 10) }, cancellationToken: ct));
        return rows.Select(r => new SecurityAlertDto
        {
            AlertId = r.AlertID, AlertType = (AlertType)r.AlertType, Severity = (AlertSeverity)r.Severity, Status = (AlertStatus)r.Status, Title = r.Title, Message = r.Message,
            Details = r.Details, EmployeeId = r.EmployeeID, EmployeeCode = r.EmployeeCode, EmployeeName = r.FullName, FirstSeenUtc = Db.Utc(r.FirstSeenUtc),
            LastSeenUtc = Db.Utc(r.LastSeenUtc), OccurrenceCount = r.OccurrenceCount
        }).ToList();
    }

    public async Task<SecurityAlertDto> ResolveAlertAsync(CallerContext caller, long alertId, ResolveAlertRequest req, CancellationToken ct)
    {
        if (!caller.Has(Permissions.SecurityAlerts)) throw OrientApiException.Forbidden("Permission security.alerts is required.");
        ArgumentNullException.ThrowIfNull(req);
        if (req.ToStatus is not (AlertStatus.Acknowledged or AlertStatus.Resolved or AlertStatus.Dismissed))
            throw OrientApiException.Validation("toStatus", "Must be Acknowledged (2), Resolved (3) or Dismissed (4).");
        var remarks = req.Remarks?.Trim() ?? "";
        if (remarks.Length > 1000) throw OrientApiException.Validation("remarks", "At most 1000 characters.");
        if (req.ToStatus != AlertStatus.Acknowledged && remarks.Length < 3) throw OrientApiException.Validation("remarks", "Remarks (at least 3 characters) are required.");
        var types = SecurityAlertTypes.Select(t => (short)t).ToList();
        await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var a = await cn.RowOrNullAsync<(short AlertType, byte Status, int? EmployeeID)>(new CommandDefinition(
                "SELECT AlertType, Status, EmployeeID FROM dbo.AppAlert WITH (UPDLOCK, HOLDLOCK) WHERE AlertID = @alertId", new { alertId }, tx, cancellationToken: ct));
            if (a is not { } alert || !types.Contains(alert.AlertType)) throw OrientApiException.NotFound("Alert not found.");
            // M-04: never act on an alert about oneself; the subject must be in scope.
            if (alert.EmployeeID == caller.EmployeeId) throw OrientApiException.Forbidden("You cannot act on an alert about yourself.");
            if (alert.EmployeeID is { } subject ? !await ScopeSql.CanSeeAsync(cn, tx, caller.EmployeeId, subject, ct) : caller.DataScope != DataScopeRules.All)
                throw OrientApiException.NotFound("Alert not found.");
            var from = (AlertStatus)alert.Status;
            if (from is AlertStatus.Resolved or AlertStatus.Dismissed) throw OrientApiException.Conflict("The alert is already closed.");
            if (from == req.ToStatus) return 0;
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppAlert
                   SET Status = @to,
                       AcknowledgedByEmployeeID = CASE WHEN @to = 2 THEN @by ELSE AcknowledgedByEmployeeID END,
                       AcknowledgedUtc = CASE WHEN @to = 2 THEN SYSUTCDATETIME() ELSE AcknowledgedUtc END,
                       ResolvedByEmployeeID = CASE WHEN @to IN (3, 4) THEN @by ELSE ResolvedByEmployeeID END,
                       ResolvedUtc = CASE WHEN @to IN (3, 4) THEN SYSUTCDATETIME() ELSE ResolvedUtc END,
                       ResolutionRemarks = CASE WHEN @to IN (3, 4) THEN @remarks ELSE ResolutionRemarks END
                 WHERE AlertID = @alertId;
                INSERT dbo.AppAlertResolution (AlertID, FromStatus, ToStatus, ByEmployeeID, Remarks, IpAddress) VALUES (@alertId, @from, @to, @by, @remarks, @ip);
                """, new
            {
                alertId, to = (byte)req.ToStatus, from = (byte)from, by = caller.EmployeeId, remarks = remarks.Length == 0 ? null : remarks,
                ip = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45)
            }, tx, cancellationToken: ct));
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Security, "AlertStatusChanged", "AppAlert", alertId.ToString(CultureInfo.InvariantCulture),
                AuditEventCategory.Security) with
            { OldValue = new { status = from.ToString() }, NewValue = new { status = req.ToStatus.ToString() } }, cn, tx, ct);
            return 0;
        }, ct);
        return (await AlertsAsync(caller, false, null, 500, ct)).FirstOrDefault(x => x.AlertId == alertId)
               ?? throw OrientApiException.NotFound("Alert not found.");
    }

    // ------------------------------------------------------------------ server-side GPS integrity (used by TrackingService)
    /// <summary>Deterministic id for a server-derived event so a re-sent batch never writes it twice.</summary>
    public static Guid ServerEventId(Guid sampleId, string reasonCode)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("orient:gpsintegrity:S:" + sampleId.ToString("N") + ":" + reasonCode));
        return new Guid(h.AsSpan(0, 16));
    }

    /// <summary>
    /// Runs <see cref="LocationIntegrityAnalyzer"/> on the location points of a GPS batch, writes Source 'S' events and raises a
    /// deduplicated SuspiciousLocationJump alert when the combined risk reaches max(Suspicious, MockLocationRiskThreshold).
    /// A single mock flag is never conclusive (at most Suspicious). Never throws (ingestion must not fail because of analysis).
    /// </summary>
    public async Task AnalyzeGpsBatchAsync(CallerContext caller, IReadOnlyList<LocationSample> samples, CancellationToken ct)
    {
        try
        {
            if (samples.Count == 0 || !await settings.GetBoolAsync(SettingKeys.GPSIntegrityCheckEnabled, true, caller.EmployeeId, ct)) return;
            var ordered = samples.OrderBy(s => s.FixTimeUtc).ToList();
            var ids = ordered.Select(s => s.Id).ToList();
            using var cn = await factory.OpenAsync(ct);
            var prev = await cn.RowOrNullAsync<(Guid GPSEventID, DateTime DeviceCaptureTimeUtc, decimal Latitude, decimal Longitude, decimal? AccuracyMeters, bool MockLocationSignal)>(
                new CommandDefinition("""
                    SELECT TOP (1) GPSEventID, DeviceCaptureTimeUtc, Latitude, Longitude, AccuracyMeters, MockLocationSignal FROM dbo.AppEmployeeGPSLog
                    WHERE EmployeeID = @emp AND EventType = 1 AND Latitude IS NOT NULL AND DeviceCaptureTimeUtc < @first AND GPSEventID NOT IN @ids
                    ORDER BY DeviceCaptureTimeUtc DESC
                    """, new { emp = caller.EmployeeId, first = ordered[0].FixTimeUtc, ids }, cancellationToken: ct));
            var previous = prev is { } p ? new LocationSample(p.GPSEventID, Db.Utc(p.DeviceCaptureTimeUtc), (double)p.Latitude, (double)p.Longitude, (double?)p.AccuracyMeters, p.MockLocationSignal) : null;
            var options = new LocationIntegrityOptions
            {
                JumpSpeedThresholdKmh = (double)await settings.GetDecimalAsync(SettingKeys.GPSJumpSpeedThresholdKmh, 180m, caller.EmployeeId, ct),
                PoorAccuracyMeters = (double)await settings.GetDecimalAsync(SettingKeys.LocationAccuracyThreshold, 100m, caller.EmployeeId, ct),
                DetectMockLocation = await settings.GetBoolAsync(SettingKeys.DetectMockLocation, true, caller.EmployeeId, ct)
            };
            var result = LocationIntegrityAnalyzer.Analyze(ordered, previous, clock.UtcNow, options);
            if (result.Findings.Count == 0) return;
            var byId = ordered.ToDictionary(s => s.Id);
            Guid? dev = caller.IsMobileSession() ? caller.DeviceId : null;
            foreach (var f in result.Findings)
            {
                var s = byId.TryGetValue(f.SampleId, out var x) ? x : null;
                await cn.ExecuteAsync(new CommandDefinition("""
                    IF NOT EXISTS (SELECT 1 FROM dbo.AppGPSIntegrityEvent WHERE EventID = @id)
                        INSERT dbo.AppGPSIntegrityEvent (EventID, EmployeeID, DeviceID, EventType, Cause, Latitude, Longitude, Accuracy, RiskLevel, ReasonCodes, Source, DeviceTimeUtc)
                        VALUES (@id, @emp, @dev, @type, 'Unknown', @lat, @lon, @acc, @risk, @reasons, 'S', @time)
                    """, new
                {
                    id = ServerEventId(f.SampleId, f.ReasonCode), emp = caller.EmployeeId, dev, type = Db.Ansi(f.ReasonCode, 40),
                    lat = s is null ? null : Db.Coord(s.Latitude), lon = s is null ? null : Db.Coord(s.Longitude), acc = Db.Measure(s?.AccuracyMeters, 9_999_999.99m),
                    risk = (byte)result.Risk, reasons = Db.Ansi(result.ReasonCodesText, 200), time = s?.FixTimeUtc
                }, cancellationToken: ct));
            }
            var threshold = Math.Max((int)LocationIntegrityRisk.Suspicious, Math.Clamp(await settings.GetIntAsync(SettingKeys.MockLocationRiskThreshold, 3, caller.EmployeeId, ct), 1, 5));
            if ((int)result.Risk >= threshold && await settings.GetBoolAsync(SettingKeys.SecurityAlertEnabled, true, caller.EmployeeId, ct))
            {
                var first = result.Findings[0];
                var s = byId.GetValueOrDefault(first.SampleId);
                var alert = await OpsWriter.RaiseAlertAsync(cn, null, AlertType.SuspiciousLocationJump,
                    result.Risk >= LocationIntegrityRisk.HighRisk ? AlertSeverity.High : AlertSeverity.Warning,
                    $"SuspiciousLocation:emp:{caller.EmployeeId}:{clock.TodayLocal():yyyyMMdd}", "Location data needs review",
                    $"Server checks found {string.Join(", ", result.ReasonCodes)} (risk {result.Risk}). {first.Detail} These are risk indicators, not proof.",
                    caller.EmployeeId, dev, caller.DepartmentId, lat: s?.Latitude, lon: s?.Longitude,
                    details: $"{SecurityAlertNature.SuspectedManipulation} (server-derived risk {result.Risk}: {result.ReasonCodesText})", ct: ct);
                if (alert.IsNew) await SecurityNotifier.NotifySupervisorsAsync(cn, settings, caller.EmployeeId, "Location data needs review",
                    "Server checks flagged location data of an employee in your team for review.", ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "GPS integrity analysis failed for employee {EmployeeId}", caller.EmployeeId);
        }
    }
}

/// <summary>In-app notifications for security/tracking alerts to the employee's manager chain holding security.alerts or tracking.view.live.</summary>
public static class SecurityNotifier
{
    public static async Task<int> NotifySupervisorsAsync(IDbConnection cn, ISettingsProvider settings, int employeeId, string title, string body, CancellationToken ct)
    {
        if (!await settings.GetBoolAsync(SettingKeys.TrackingAlertEnabled, true, employeeId, ct)) return 0;
        var recipients = (await cn.QueryAsync<int>(new CommandDefinition("""
            WITH chain AS (
                SELECT m.EmployeeID, m.ManagerEmployeeID, 1 AS Depth FROM dbo.AppEmployee AS e JOIN dbo.AppEmployee AS m ON m.EmployeeID = e.ManagerEmployeeID
                WHERE e.EmployeeID = @employeeId
                UNION ALL
                SELECT m.EmployeeID, m.ManagerEmployeeID, c.Depth + 1 FROM chain AS c JOIN dbo.AppEmployee AS m ON m.EmployeeID = c.ManagerEmployeeID WHERE c.Depth < 10)
            SELECT DISTINCT c.EmployeeID FROM chain AS c JOIN dbo.AppEmployee AS m ON m.EmployeeID = c.EmployeeID AND m.IsActive = 1
            WHERE c.EmployeeID <> @employeeId
              AND EXISTS (SELECT 1 FROM dbo.fn_AppEffectivePermissions(c.EmployeeID) AS p WHERE p.PermissionCode IN ('security.alerts', 'tracking.view.live'))
            """, new { employeeId }, cancellationToken: ct))).ToList();
        foreach (var r in recipients) await OpsWriter.NotifyAsync(cn, null, r, title, body, "Security", ct: ct);
        return recipients.Count;
    }

    /// <summary>TrackingAlertRecipients (comma-separated e-mails) ⇒ AppEmailOutbox.</summary>
    public static async Task QueueEmailAsync(IDbConnection cn, ISettingsProvider settings, string subject, string body, long alertId, CancellationToken ct)
    {
        var list = await settings.GetAsync(SettingKeys.TrackingAlertRecipients, null, ct);
        if (string.IsNullOrWhiteSpace(list)) return;
        var to = string.Join(",", list.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(a => a.Contains('@')));
        if (to.Length == 0) return;
        await cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppEmailOutbox (ToAddress, Subject, Body, IsHtml, ReferenceType, ReferenceID) VALUES (@to, @subject, @body, 0, 'AppAlert', @id)
            """, new { to = Db.Truncate(to, 1000), subject = Db.Truncate(subject, 300), body, id = alertId.ToString(CultureInfo.InvariantCulture) }, cancellationToken: ct));
    }
}
