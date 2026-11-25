using System.Data;
using Dapper;
using Orient.Application.Common;
using Orient.Application.Rules;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>Attendance and duty-session ingestion (idempotent on the client GUIDs) and the related reads.</summary>
public sealed class AttendanceDutyService(IngestionSupport s, RuleContextLoader rules)
{
    // ------------------------------------------------------------------ Attendance
    public async Task<SubmitResult> SubmitAttendanceAsync(CallerContext caller, AttendanceSubmitRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, now, s.MaxEvidenceBytes);
        if (await s.TryExistingAsync(OwnerType.Attendance, req.AttendanceId, caller, ct) is { } existing) return existing;

        using (var cn = await s.Factory.OpenAsync(ct))
        {
            var allowed = (await cn.QueryAsync<byte>(new CommandDefinition("SELECT Category FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @id",
                new { id = caller.EmployeeId }, cancellationToken: ct))).ToList();
            if (allowed.Count > 0 && !allowed.Contains((byte)req.Category))
                throw OrientApiException.Validation("category", $"Attendance category {req.Category} is not allowed for this employee.");
            if (req.ReportingLocationId is { } loc && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.AppReportingLocation WHERE ReportingLocationID = @loc AND IsActive = 1", new { loc }, cancellationToken: ct)) == 0)
                throw OrientApiException.Validation("reportingLocationId", "Unknown or inactive reporting location.");
        }
        await s.EnforceBlockingAsync(caller, req.Location, req.Signals, "Attendance", ct);

        try
        {
            return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
            {
                if (await OwnerTables.GetAsync(cn, tx, OwnerType.Attendance, req.AttendanceId, ct, lockRow: true) is { } again)
                    return await IngestionSupport.ExistingResultAsync(cn, tx, OwnerType.Attendance, req.AttendanceId, again, caller, ct);

                await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Attendance, req.AttendanceId, caller.EmployeeId, req.Evidence, ct);
                var dups = await ImageDuplicates.ExactOnlyAsync(cn, tx, req.AttendanceId, req.Evidence, ct);
                var ctx = await rules.AttendanceAsync(cn, tx, caller.EmployeeId, req, now, dups, ct);
                var (results0, distance, inside) = AttendanceRules.Evaluate(ctx);
                var results = results0.Concat(VerificationWriter.ManualCaptureFlags(req.Evidence)).ToList();
                var (score, level) = IngestionSupport.Risk(results);
                var status = req.Evidence.Count > 0 ? VerificationStatus.Received : VerificationStatus.UnderVerification;
                var dateLocal = s.Clock.LocalDate(req.DeviceCaptureTimeUtc);
                var fix = req.Location;
                var sig = req.Signals;

                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppAttendance (AttendanceID, EmployeeID, DeviceID, AttendanceType, Category, ReportingLocationID, AttendanceDateLocal,
                        DeviceCaptureTimeUtc, ServerReceivedUtc, Latitude, Longitude, AccuracyMeters, AltitudeMeters, SpeedMps, HeadingDegrees, FixTimeUtc,
                        LocationProvider, IsMockLocation, MockLocationAppDetected, DeveloperOptionsEnabled, RootIndicators, IsEmulator, AutoTimeEnabled,
                        BatteryPercent, IsCharging, NetworkType, Remarks, CapturedOffline, SettingsVersion, ClockSkewSeconds, DistanceFromLocationMeters,
                        InsideGeofence, EvidenceDeclaredCount, VerificationStatus, RiskScore, RiskLevel, Flags, UpdatedUtc)
                    VALUES (@Id, @Emp, @Dev, @Type, @Cat, @Loc, @DateLocal, @Capture, @Now, @Lat, @Lon, @Acc, @Alt, @Speed, @Heading, @FixTime,
                        @Provider, @IsMock, @MockApp, @DevOpt, @Root, @Emu, @AutoTime, @Battery, @Charging, @Network, @Remarks, @Offline, @SettingsVersion,
                        @Skew, @Distance, @Inside, @EvCount, @Status, @Score, @Level, @Flags, @Now)
                    """, new
                {
                    Id = req.AttendanceId, Emp = caller.EmployeeId, Dev = caller.DeviceId, Type = (byte)req.AttendanceType, Cat = (byte)req.Category,
                    Loc = req.ReportingLocationId, DateLocal = dateLocal, Capture = req.DeviceCaptureTimeUtc, Now = now,
                    Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude), Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters),
                    Speed = Db.Measure(fix?.SpeedMps), Heading = Db.Measure(fix?.HeadingDegrees), FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20),
                    IsMock = fix?.IsMock, MockApp = sig.MockLocationAppDetected, DevOpt = sig.DeveloperOptionsEnabled, Root = sig.RootIndicators, Emu = sig.IsEmulator,
                    AutoTime = sig.AutoTimeEnabled, Battery = Db.Battery(sig.BatteryPercent), Charging = sig.IsCharging, Network = Db.Truncate(sig.NetworkType, 30),
                    req.Remarks, Offline = req.CapturedOffline, req.SettingsVersion, Skew = IngestionSupport.ClockSkewSeconds(caller, now),
                    Distance = distance is null ? (decimal?)null : Math.Round((decimal)Math.Min(distance.Value, 99_999_999), 2), Inside = inside,
                    EvCount = (byte)req.Evidence.Count, Status = (byte)status, Score = score, Level = (byte)level, Flags = VerificationWriter.Flags(results)
                }, tx, cancellationToken: ct));
                await VerificationWriter.InsertAsync(cn, tx, OwnerType.Attendance, req.AttendanceId, results, now, ct);
                await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.Attendance, req.DeviceCaptureTimeUtc, dateLocal,
                    $"Attendance {req.AttendanceType} ({req.Category})", caller.DeviceId, fix?.Latitude, fix?.Longitude, OwnerType.Attendance, req.AttendanceId,
                    status, req.Evidence.Count, ct);
                return new SubmitResult
                {
                    Id = req.AttendanceId, Status = status, ServerReceivedUtc = now,
                    MissingEvidenceIds = req.Evidence.Select(e => e.EvidenceId).ToList(), Warnings = IngestionSupport.Warnings(results)
                };
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            var replay = await s.TryExistingAsync(OwnerType.Attendance, req.AttendanceId, caller, ct);
            if (replay is null) throw;
            return replay;
        }
    }

    private sealed class AttendanceRow
    {
        public Guid AttendanceID { get; set; }
        public byte AttendanceType { get; set; }
        public byte Category { get; set; }
        public string? LocationName { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public DateTime ServerReceivedUtc { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyMeters { get; set; }
        public decimal? DistanceFromLocationMeters { get; set; }
        public bool? InsideGeofence { get; set; }
        public byte VerificationStatus { get; set; }
        public byte RiskLevel { get; set; }
        public string? Flags { get; set; }
    }

    public async Task<IReadOnlyList<AttendanceDto>> MineAsync(CallerContext caller, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var (from, to) = Range(fromUtc, toUtc, s.Clock.UtcNow, 31, 92);
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<AttendanceRow>(new CommandDefinition("""
            SELECT TOP (1000) a.AttendanceID, a.AttendanceType, a.Category, l.LocationName, a.DeviceCaptureTimeUtc, a.ServerReceivedUtc, a.Latitude, a.Longitude,
                   a.AccuracyMeters, a.DistanceFromLocationMeters, a.InsideGeofence, a.VerificationStatus, a.RiskLevel, a.Flags
            FROM dbo.AppAttendance AS a LEFT JOIN dbo.AppReportingLocation AS l ON l.ReportingLocationID = a.ReportingLocationID
            WHERE a.EmployeeID = @emp AND a.DeviceCaptureTimeUtc >= @from AND a.DeviceCaptureTimeUtc < @to
            ORDER BY a.DeviceCaptureTimeUtc DESC
            """, new { emp = caller.EmployeeId, from, to }, cancellationToken: ct));
        return rows.Select(r => new AttendanceDto
        {
            AttendanceId = r.AttendanceID, AttendanceType = (AttendanceType)r.AttendanceType, Category = (AttendanceCategory)r.Category,
            ReportingLocationName = r.LocationName, DeviceCaptureTimeUtc = Db.Utc(r.DeviceCaptureTimeUtc), ServerReceivedUtc = Db.Utc(r.ServerReceivedUtc),
            Latitude = (double?)r.Latitude, Longitude = (double?)r.Longitude, AccuracyMeters = (double?)r.AccuracyMeters,
            DistanceFromLocationMeters = (double?)r.DistanceFromLocationMeters, InsideGeofence = r.InsideGeofence,
            Status = (VerificationStatus)r.VerificationStatus, Risk = (RiskLevel)r.RiskLevel, Flags = VerificationWriter.FlagList(r.Flags)
        }).ToList();
    }

    /// <summary>Validates and clamps a [from, to) range (defaults: last <paramref name="defaultDays"/> days; max <paramref name="maxDays"/>).</summary>
    public static (DateTime From, DateTime To) Range(DateTime? fromUtc, DateTime? toUtc, DateTime nowUtc, int defaultDays, int maxDays)
    {
        var to = toUtc ?? nowUtc.AddDays(1);
        var from = fromUtc ?? to.AddDays(-defaultDays);
        if (from >= to) throw OrientApiException.Validation("fromUtc", "fromUtc must be before toUtc.");
        if ((to - from).TotalDays > maxDays) throw OrientApiException.Validation("fromUtc", $"The range may not exceed {maxDays} days.");
        return (from, to);
    }

    // ------------------------------------------------------------------ Duty
    private sealed class DutyRow
    {
        public Guid DutySessionID { get; set; }
        public int EmployeeID { get; set; }
        public byte Status { get; set; }
        public DateTime DeviceStartTimeUtc { get; set; }
        public DateTime? DeviceEndTimeUtc { get; set; }
        public DateTime? ServerEndReceivedUtc { get; set; }
        public DateTime StartDateLocal { get; set; }
        public int TrackingIntervalSeconds { get; set; }
        public byte VerificationStatus { get; set; }
        public DateTime ServerStartReceivedUtc { get; set; }
    }

    private const string DutyColumns = "DutySessionID, EmployeeID, Status, DeviceStartTimeUtc, DeviceEndTimeUtc, ServerEndReceivedUtc, StartDateLocal, TrackingIntervalSeconds, VerificationStatus, ServerStartReceivedUtc";

    /// <summary>
    /// Starts a duty (tracking) session. Overlap rule (AllowConcurrentDutySessions = false): another active session of the employee ⇒ 409
    /// DUTY_ALREADY_ACTIVE (extension activeDutySessionId) unless that session started on an earlier local date, in which case it is closed
    /// server-side (ServerForced) — a lost duty-end must not block a new working day.
    /// </summary>
    public async Task<SubmitResult> StartDutyAsync(CallerContext caller, DutyStartRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, now, s.MaxEvidenceBytes);
        var evidence = req.Evidence ?? Array.Empty<EvidenceRef>();
        if (await s.TryExistingAsync(OwnerType.DutySession, req.DutySessionId, caller, ct) is { } existing) return existing;
        await s.EnforceBlockingAsync(caller, req.Location, req.Signals, "Duty start", ct);
        var allowConcurrent = await s.Settings.GetBoolAsync(SettingKeys.AllowConcurrentDutySessions, false, caller.EmployeeId, ct);
        var startLocal = s.Clock.LocalDate(req.DeviceStartTimeUtc);

        try
        {
            return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
            {
                if (await OwnerTables.GetAsync(cn, tx, OwnerType.DutySession, req.DutySessionId, ct, lockRow: true) is { } again)
                    return await IngestionSupport.ExistingResultAsync(cn, tx, OwnerType.DutySession, req.DutySessionId, again, caller, ct);

                var warnings = new List<string>();
                if (!allowConcurrent)
                {
                    var active = (await cn.QueryAsync<DutyRow>(new CommandDefinition($"""
                        SELECT {DutyColumns} FROM dbo.AppDutySession WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @emp AND Status = 1
                        """, new { emp = caller.EmployeeId }, tx, cancellationToken: ct))).ToList();
                    foreach (var a in active)
                    {
                        if (a.StartDateLocal.Date < startLocal && a.DeviceStartTimeUtc < req.DeviceStartTimeUtc)
                        {
                            await cn.ExecuteAsync(new CommandDefinition("""
                                UPDATE dbo.AppDutySession SET Status = 3, EndReason = 'ServerForced', ServerEndReceivedUtc = @now, UpdatedUtc = @now
                                WHERE DutySessionID = @id AND Status = 1
                                """, new { id = a.DutySessionID, now }, tx, cancellationToken: ct));
                            await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.DutyEnd, now, s.Clock.LocalDate(now),
                                "Previous duty session closed by the server (new duty started on a later day)", caller.DeviceId, refType: OwnerType.DutySession,
                                refId: a.DutySessionID, ct: ct);
                            warnings.Add("PREVIOUS_DUTY_AUTO_CLOSED");
                        }
                        else
                            throw OrientApiException.Conflict("Another duty session is still active. End it before starting a new one.", ErrorCodes.DutyAlreadyActive,
                                new Dictionary<string, object?> { ["activeDutySessionId"] = a.DutySessionID });
                    }
                }

                await EvidenceStore.DeclareAsync(cn, tx, OwnerType.DutySession, req.DutySessionId, caller.EmployeeId, evidence, ct);
                var dups = await ImageDuplicates.ExactOnlyAsync(cn, tx, req.DutySessionId, evidence, ct);
                var results = await rules.DutyAsync(caller.EmployeeId, req.Location, req.Signals, req.DeviceStartTimeUtc, req.CapturedOffline, now, evidence, dups, ct);
                var (score, level) = IngestionSupport.Risk(results);
                var status = evidence.Count > 0 ? VerificationStatus.Received : VerificationStatus.UnderVerification;
                var fix = req.Location;
                var sig = req.Signals;
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppDutySession (DutySessionID, EmployeeID, DeviceID, Status, StartDateLocal, TrackingIntervalSeconds, SettingsVersion,
                        DeviceStartTimeUtc, ServerStartReceivedUtc, StartLatitude, StartLongitude, StartAccuracyMeters, StartAltitudeMeters, StartFixTimeUtc,
                        StartLocationProvider, StartIsMockLocation, StartCapturedOffline, StartClockSkewSeconds, MockLocationAppDetected, DeveloperOptionsEnabled,
                        RootIndicators, IsEmulator, AutoTimeEnabled, StartBatteryPercent, StartIsCharging, StartNetworkType,
                        VerificationStatus, RiskScore, RiskLevel, Flags, UpdatedUtc)
                    VALUES (@Id, @Emp, @Dev, 1, @StartLocal, @Interval, @SettingsVersion, @Start, @Now, @Lat, @Lon, @Acc, @Alt, @FixTime, @Provider, @IsMock,
                        @Offline, @Skew, @MockApp, @DevOpt, @Root, @Emu, @AutoTime, @Battery, @Charging, @Network, @Status, @Score, @Level, @Flags, @Now)
                    """, new
                {
                    Id = req.DutySessionId, Emp = caller.EmployeeId, Dev = caller.DeviceId, StartLocal = startLocal, Interval = req.TrackingIntervalSeconds,
                    req.SettingsVersion, Start = req.DeviceStartTimeUtc, Now = now, Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude),
                    Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters), FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20),
                    IsMock = fix?.IsMock, Offline = req.CapturedOffline, Skew = IngestionSupport.ClockSkewSeconds(caller, now),
                    MockApp = sig.MockLocationAppDetected, DevOpt = sig.DeveloperOptionsEnabled, Root = sig.RootIndicators, Emu = sig.IsEmulator, AutoTime = sig.AutoTimeEnabled,
                    Battery = Db.Battery(sig.BatteryPercent), Charging = sig.IsCharging, Network = Db.Truncate(sig.NetworkType, 30),
                    Status = (byte)status, Score = score, Level = (byte)level, Flags = VerificationWriter.Flags(results)
                }, tx, cancellationToken: ct));
                await VerificationWriter.InsertAsync(cn, tx, OwnerType.DutySession, req.DutySessionId, results, now, ct);
                await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.DutyStart, req.DeviceStartTimeUtc, startLocal, "Duty started",
                    caller.DeviceId, fix?.Latitude, fix?.Longitude, OwnerType.DutySession, req.DutySessionId, status, evidence.Count, ct);
                return new SubmitResult
                {
                    Id = req.DutySessionId, Status = status, ServerReceivedUtc = now, MissingEvidenceIds = evidence.Select(e => e.EvidenceId).ToList(),
                    Warnings = warnings.Concat(IngestionSupport.Warnings(results)).ToList()
                };
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            var replay = await s.TryExistingAsync(OwnerType.DutySession, req.DutySessionId, caller, ct);
            if (replay is null) throw;
            return replay;
        }
    }

    /// <summary>
    /// Ends a duty session. Unknown session ⇒ 409 NO_ACTIVE_DUTY (the start record may still be in the phone's outbox: the app retries later).
    /// Already ended / auto-closed ⇒ 200 AlreadyExisted (device end details are filled in if the server had auto-closed it).
    /// </summary>
    public async Task<SubmitResult> EndDutyAsync(CallerContext caller, DutyEndRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, now);
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var d = await cn.QuerySingleOrDefaultAsync<DutyRow>(new CommandDefinition($"SELECT {DutyColumns} FROM dbo.AppDutySession WITH (UPDLOCK, HOLDLOCK) WHERE DutySessionID = @id",
                new { id = req.DutySessionId }, tx, cancellationToken: ct));
            if (d is null)
                throw OrientApiException.Conflict("The duty session has not been received yet. Upload the duty start first.", ErrorCodes.NoActiveDuty);
            if (d.EmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This duty session belongs to another employee.");
            if (req.DeviceEndTimeUtc < d.DeviceStartTimeUtc.AddMinutes(-5))
                throw OrientApiException.Validation("deviceEndTimeUtc", "Duty end is before duty start.");

            var alreadyEnded = d.Status != (byte)DutyStatus.Active;
            if (alreadyEnded && d.DeviceEndTimeUtc is not null)
                return new SubmitResult { Id = d.DutySessionID, AlreadyExisted = true, Status = (VerificationStatus)d.VerificationStatus, ServerReceivedUtc = Db.Utc(d.ServerStartReceivedUtc) };

            var fix = req.Location;
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppDutySession
                   SET Status = CASE WHEN Status = 1 THEN 2 ELSE Status END,
                       EndReason = CASE WHEN Status = 1 THEN @Reason ELSE EndReason END,
                       DeviceEndTimeUtc = @End, ServerEndReceivedUtc = ISNULL(ServerEndReceivedUtc, @Now), EndLatitude = @Lat, EndLongitude = @Lon,
                       EndAccuracyMeters = @Acc, EndAltitudeMeters = @Alt, EndFixTimeUtc = @FixTime, EndLocationProvider = @Provider, EndIsMockLocation = @IsMock,
                       EndCapturedOffline = @Offline, UpdatedUtc = @Now
                 WHERE DutySessionID = @Id
                """, new
            {
                Id = d.DutySessionID, Reason = Db.Ansi(req.EndReason, 30), End = req.DeviceEndTimeUtc, Now = now, Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude),
                Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters), FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20),
                IsMock = fix?.IsMock, Offline = req.CapturedOffline
            }, tx, cancellationToken: ct));
            await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.DutyEnd, req.DeviceEndTimeUtc, s.Clock.LocalDate(req.DeviceEndTimeUtc),
                $"Duty ended ({req.EndReason})", caller.DeviceId, fix?.Latitude, fix?.Longitude, OwnerType.DutySession, d.DutySessionID, ct: ct);
            return new SubmitResult { Id = d.DutySessionID, AlreadyExisted = alreadyEnded, Status = (VerificationStatus)d.VerificationStatus, ServerReceivedUtc = now };
        }, ct);
    }

    public async Task<DutySessionDto?> CurrentDutyAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var d = await cn.QueryFirstOrDefaultAsync<DutyRow>(new CommandDefinition($"""
            SELECT TOP (1) {DutyColumns} FROM dbo.AppDutySession WHERE EmployeeID = @emp AND Status = 1 ORDER BY DeviceStartTimeUtc DESC
            """, new { emp = caller.EmployeeId }, cancellationToken: ct));
        return d is null ? null : new DutySessionDto
        {
            DutySessionId = d.DutySessionID, Status = (DutyStatus)d.Status, StartUtc = Db.Utc(d.DeviceStartTimeUtc), EndUtc = Db.Utc(d.DeviceEndTimeUtc),
            TrackingIntervalSeconds = d.TrackingIntervalSeconds
        };
    }
}
