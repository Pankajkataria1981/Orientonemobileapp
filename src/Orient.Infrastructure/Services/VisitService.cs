using System.Data;
using Dapper;
using Orient.Application.Common;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>Visits: create → check-in → activities → check-out (all idempotent), supervisor planning and approval, reads.</summary>
public sealed class VisitService(IngestionSupport s, RuleContextLoader rules, EmployeeDirectory directory)
{
    public async Task<SubmitResult> CreateAsync(CallerContext caller, VisitCreateRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, now);
        if (await s.TryExistingAsync(OwnerType.Visit, req.VisitId, caller, ct) is { } existing) return existing;
        try
        {
            return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
            {
                if (await OwnerTables.GetAsync(cn, tx, OwnerType.Visit, req.VisitId, ct, lockRow: true) is { } again)
                    return await IngestionSupport.ExistingResultAsync(cn, tx, OwnerType.Visit, req.VisitId, again, caller, ct);
                if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppVisitTypeMaster WHERE VisitTypeID = @id AND IsActive = 1",
                        new { id = req.VisitTypeId }, tx, cancellationToken: ct)) == 0)
                    throw OrientApiException.Validation("visitTypeId", "Unknown or inactive visit type.");
                if (req.VisitPurposeId is { } pid && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                        "SELECT COUNT(*) FROM dbo.AppVisitPurposeMaster WHERE VisitPurposeID = @pid AND IsActive = 1", new { pid }, tx, cancellationToken: ct)) == 0)
                    throw OrientApiException.Validation("visitPurposeId", "Unknown or inactive visit purpose.");

                int? partyId = null;
                if (req.AssignmentId is { } aid)
                {
                    var a = await cn.RowOrNullAsync<(int AssignedEmployeeID, byte Status, Guid? VisitID, int? PartyID)>(new CommandDefinition(
                        "SELECT AssignedEmployeeID, Status, VisitID, PartyID FROM dbo.AppVisitAssignment WITH (UPDLOCK) WHERE AssignmentID = @aid", new { aid }, tx, cancellationToken: ct));
                    if (a is null || a.Value.AssignedEmployeeID != caller.EmployeeId)
                        throw OrientApiException.Validation("assignmentId", "The planned visit was not found for this employee.");
                    if (a.Value.VisitID is { } other && other != req.VisitId)
                        throw OrientApiException.Conflict("This planned visit was already started with another visit id.");
                    partyId = a.Value.PartyID;
                }

                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppVisitMaster (VisitID, EmployeeID, DeviceID, AssignmentID, VisitTypeID, VisitPurposeID, PartyID, DutySessionID, PartyName, ContactPerson,
                        ContactPhone, Purpose, PlannedLocationText, PlannedLatitude, PlannedLongitude, Remarks, DeviceCreatedUtc, ServerCreatedUtc, VisitDateLocal, Status,
                        VerificationStatus, UpdatedUtc)
                    VALUES (@Id, @Emp, @Dev, @Aid, @TypeId, @PurposeId, @PartyId,
                        (SELECT TOP (1) DutySessionID FROM dbo.AppDutySession WHERE EmployeeID = @Emp AND Status = 1 ORDER BY DeviceStartTimeUtc DESC),
                        @Party, @Contact, @Phone, @Purpose, @LocText, @Lat, @Lon, @Remarks, @Created, @Now, @DateLocal, 1, 0, @Now);
                    UPDATE dbo.AppVisitAssignment SET VisitID = @Id, UpdatedUtc = @Now WHERE AssignmentID = @Aid AND VisitID IS NULL;
                    """, new
                {
                    Id = req.VisitId, Emp = caller.EmployeeId, Dev = caller.DeviceId, Aid = req.AssignmentId, TypeId = req.VisitTypeId, PurposeId = req.VisitPurposeId,
                    PartyId = partyId, Party = req.PartyName.Trim(), Contact = req.ContactPerson, Phone = req.ContactPhone, req.Purpose, LocText = req.PlannedLocationText,
                    Lat = Db.Coord(req.PlannedLatitude), Lon = Db.Coord(req.PlannedLongitude), req.Remarks, Created = req.DeviceCreatedUtc, Now = now,
                    DateLocal = s.Clock.LocalDate(req.DeviceCreatedUtc)
                }, tx, cancellationToken: ct));
                return new SubmitResult { Id = req.VisitId, Status = VerificationStatus.Received, ServerReceivedUtc = now };
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            var replay = await s.TryExistingAsync(OwnerType.Visit, req.VisitId, caller, ct);
            if (replay is null) throw;
            return replay;
        }
    }

    private sealed class VisitState
    {
        public int EmployeeID { get; set; }
        public byte Status { get; set; }
        public DateTime? DeviceCheckInUtc { get; set; }
        public DateTime? DeviceCheckOutUtc { get; set; }
        public Guid? AssignmentID { get; set; }
        public byte VerificationStatus { get; set; }
        public DateTime ServerCreatedUtc { get; set; }
    }

    private static async Task<VisitState> LockVisitAsync(IDbConnection cn, IDbTransaction tx, Guid visitId, CallerContext caller, CancellationToken ct)
    {
        var v = await cn.QuerySingleOrDefaultAsync<VisitState>(new CommandDefinition("""
            SELECT EmployeeID, Status, DeviceCheckInUtc, DeviceCheckOutUtc, AssignmentID, VerificationStatus, ServerCreatedUtc
            FROM dbo.AppVisitMaster WITH (UPDLOCK, HOLDLOCK) WHERE VisitID = @visitId
            """, new { visitId }, tx, cancellationToken: ct));
        if (v is null) throw OrientApiException.NotFound("The visit has not been received yet. Upload the visit first.");
        if (v.EmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This visit belongs to another employee.");
        return v;
    }

    private async Task<(VerificationStatus Status, IReadOnlyList<string> Warnings)> EvaluateAsync(IDbConnection cn, IDbTransaction tx, Guid visitId, bool final, DateTime now, CancellationToken ct)
    {
        var evidence = await EvidenceStore.ForOwnerAsync(cn, tx, OwnerType.Visit, visitId, ct);
        var dups = await ImageDuplicates.ExactOnlyAsync(cn, tx, visitId, evidence.Select(e => e.ToRef()).ToList(), ct);
        var eval = await rules.VisitAsync(cn, tx, visitId, now, dups, evidence, ct) ?? throw OrientApiException.NotFound();
        var (score, level) = IngestionSupport.Risk(eval.Results);
        var status = final && evidence.All(e => e.ReceivedUtc is not null) ? VerificationStatus.UnderVerification : VerificationStatus.Received;
        await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppVisitMaster SET RiskScore = @score, RiskLevel = @level, Flags = @flags, CheckInDistanceFromPlannedMeters = @dist,
                   VerificationStatus = CASE WHEN VerificationStatus IN (0, 1) THEN @status ELSE VerificationStatus END, UpdatedUtc = @now
            WHERE VisitID = @visitId
            """, new
        {
            score, level = (byte)level, flags = VerificationWriter.Flags(eval.Results), status = (byte)status, now, visitId,
            dist = eval.DistanceFromPlannedMeters is { } d ? Math.Round((decimal)Math.Min(d, 99_999_999), 2) : (decimal?)null
        }, tx, cancellationToken: ct));
        await VerificationWriter.InsertAsync(cn, tx, OwnerType.Visit, visitId, eval.Results, now, ct);
        return (status, IngestionSupport.Warnings(eval.Results));
    }

    public async Task<SubmitResult> CheckInAsync(CallerContext caller, Guid visitId, VisitCheckInRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, visitId, now, s.MaxEvidenceBytes);
        await s.EnforceBlockingAsync(caller, req.Location, req.Signals, "Visit check-in", ct);
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var v = await LockVisitAsync(cn, tx, visitId, caller, ct);
            if (v.DeviceCheckInUtc is not null)
                return new SubmitResult
                {
                    Id = visitId, AlreadyExisted = true, Status = (VerificationStatus)v.VerificationStatus, ServerReceivedUtc = Db.Utc(v.ServerCreatedUtc),
                    MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
                };
            if (v.Status is (byte)VisitStatus.Cancelled or (byte)VisitStatus.Completed) throw OrientApiException.Conflict("The visit is closed.");

            await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Visit, visitId, caller.EmployeeId, req.Evidence, ct);
            var fix = req.Location;
            var sig = req.Signals;
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppVisitMaster
                   SET DeviceCheckInUtc = @At, ServerCheckInReceivedUtc = @Now, CheckInLatitude = @Lat, CheckInLongitude = @Lon, CheckInAccuracyMeters = @Acc,
                       CheckInAltitudeMeters = @Alt, CheckInFixTimeUtc = @FixTime, CheckInLocationProvider = @Provider, CheckInIsMockLocation = @IsMock,
                       CheckInResolvedAddress = @Address, CheckInCapturedOffline = @Offline, CheckInClockSkewSeconds = @Skew, MockLocationAppDetected = @MockApp,
                       DeveloperOptionsEnabled = @DevOpt, RootIndicators = @Root, IsEmulator = @Emu, AutoTimeEnabled = @AutoTime, CheckInBatteryPercent = @Battery,
                       CheckInIsCharging = @Charging, CheckInNetworkType = @Network, VisitDateLocal = @DateLocal, Status = 2, UpdatedUtc = @Now
                 WHERE VisitID = @Id;
                UPDATE dbo.AppVisitAssignment SET Status = 2, UpdatedUtc = @Now WHERE AssignmentID = @Aid AND Status = 1;
                """, new
            {
                Id = visitId, Aid = v.AssignmentID, At = req.DeviceCheckInUtc, Now = now, Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude),
                Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters), FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20),
                IsMock = fix?.IsMock, Address = req.ResolvedAddress, Offline = req.CapturedOffline, Skew = IngestionSupport.ClockSkewSeconds(caller, now),
                MockApp = sig.MockLocationAppDetected, DevOpt = sig.DeveloperOptionsEnabled, Root = sig.RootIndicators, Emu = sig.IsEmulator, AutoTime = sig.AutoTimeEnabled,
                Battery = Db.Battery(sig.BatteryPercent), Charging = sig.IsCharging, Network = Db.Truncate(sig.NetworkType, 30),
                DateLocal = s.Clock.LocalDate(req.DeviceCheckInUtc)
            }, tx, cancellationToken: ct));
            var (status, warnings) = await EvaluateAsync(cn, tx, visitId, final: false, now, ct);
            await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.VisitCheckIn, req.DeviceCheckInUtc, s.Clock.LocalDate(req.DeviceCheckInUtc),
                "Visit check-in", caller.DeviceId, fix?.Latitude, fix?.Longitude, OwnerType.Visit, visitId, status, req.Evidence.Count, ct);
            return new SubmitResult
            {
                Id = visitId, Status = status, ServerReceivedUtc = now, Warnings = warnings,
                MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
            };
        }, ct);
    }

    public async Task<SubmitResult> ActivityAsync(CallerContext caller, Guid visitId, VisitActivityRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, visitId, now, s.MaxEvidenceBytes);
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var v = await LockVisitAsync(cn, tx, visitId, caller, ct);
            var exists = await cn.RowOrNullAsync<(Guid VisitID, int EmployeeID)>(new CommandDefinition(
                "SELECT VisitID, EmployeeID FROM dbo.AppVisitActivity WHERE VisitActivityID = @id", new { id = req.ActivityId }, tx, cancellationToken: ct));
            if (exists is { } e)
            {
                if (e.VisitID != visitId || e.EmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This activity id is already used by another record.");
                return new SubmitResult
                {
                    Id = req.ActivityId, AlreadyExisted = true, Status = (VerificationStatus)v.VerificationStatus, ServerReceivedUtc = now,
                    MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
                };
            }
            // Security review L-08: a closed or finally decided visit cannot be changed afterwards. Activity captured while the visit was
            // open but uploaded late (offline) is still accepted. A refused item stays on the phone with the error shown (never discarded).
            if (v.Status is (byte)VisitStatus.Cancelled or (byte)VisitStatus.Missed)
                throw OrientApiException.Conflict("This visit was cancelled or marked missed; activities can no longer be added.");
            if (v.VerificationStatus is (byte)VerificationStatus.Verified or (byte)VerificationStatus.Rejected)
                throw OrientApiException.Conflict("This visit has already been verified or rejected; it can no longer be changed. Record a new visit instead.");
            if (v.DeviceCheckOutUtc is { } checkedOut && req.DeviceCapturedUtc > checkedOut.AddSeconds(30)) // same phone clock for both
                throw OrientApiException.Conflict("The activity was recorded after the visit check-out; it cannot be added to a completed visit.");
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppVisitActivity (VisitActivityID, VisitID, EmployeeID, DeviceCapturedUtc, ServerReceivedUtc, Notes, WorkDetails, ContactDetails)
                VALUES (@Id, @VisitId, @Emp, @At, @Now, @Notes, @Work, @Contact)
                """, new { Id = req.ActivityId, VisitId = visitId, Emp = caller.EmployeeId, At = req.DeviceCapturedUtc, Now = now, req.Notes, Work = req.WorkDetails, Contact = req.ContactDetails },
                tx, cancellationToken: ct));
            if (req.Checklist.Count > 0)
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppVisitChecklistResult (VisitID, VisitActivityID, ItemText, Done, Remark) VALUES (@VisitId, @ActivityId, @Item, @Done, @Remark)
                    """, req.Checklist.Select(c => new { VisitId = visitId, req.ActivityId, Item = c.Item.Trim(), c.Done, c.Remark }).ToArray(), tx, cancellationToken: ct));
            await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Visit, visitId, caller.EmployeeId, req.Evidence, ct);
            if (req.Evidence.Count > 0 && v.VerificationStatus == (byte)VerificationStatus.UnderVerification)
                await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppVisitMaster SET VerificationStatus = 0, UpdatedUtc = @now WHERE VisitID = @visitId",
                    new { now, visitId }, tx, cancellationToken: ct));
            return new SubmitResult
            {
                Id = req.ActivityId, Status = req.Evidence.Count > 0 && v.VerificationStatus == 1 ? VerificationStatus.Received : (VerificationStatus)v.VerificationStatus,
                ServerReceivedUtc = now, MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
            };
        }, ct);
    }

    public async Task<SubmitResult> CheckOutAsync(CallerContext caller, Guid visitId, VisitCheckOutRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, visitId, now, s.MaxEvidenceBytes);
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var v = await LockVisitAsync(cn, tx, visitId, caller, ct);
            if (v.DeviceCheckOutUtc is not null)
                return new SubmitResult
                {
                    Id = visitId, AlreadyExisted = true, Status = (VerificationStatus)v.VerificationStatus, ServerReceivedUtc = Db.Utc(v.ServerCreatedUtc),
                    MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
                };
            if (v.DeviceCheckInUtc is null)
                throw OrientApiException.Conflict("The visit check-in has not been received yet. Upload the check-in first.");

            await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Visit, visitId, caller.EmployeeId, req.Evidence, ct);
            var fix = req.Location;
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppVisitMaster
                   SET DeviceCheckOutUtc = @At, ServerCheckOutReceivedUtc = @Now, CheckOutLatitude = @Lat, CheckOutLongitude = @Lon, CheckOutAccuracyMeters = @Acc,
                       CheckOutAltitudeMeters = @Alt, CheckOutFixTimeUtc = @FixTime, CheckOutLocationProvider = @Provider, CheckOutIsMockLocation = @IsMock,
                       CheckOutCapturedOffline = @Offline, Outcome = @Outcome, WorkCompleted = @Work, FollowUpRequired = @FollowUp, FollowUpDateUtc = @FollowUpDate,
                       NextAction = @Next, CheckOutRemarks = @Remarks, Status = 3, UpdatedUtc = @Now
                 WHERE VisitID = @Id;
                UPDATE dbo.AppVisitAssignment SET Status = 3, UpdatedUtc = @Now WHERE AssignmentID = @Aid AND Status IN (1, 2);
                IF @FollowUp = 1 AND NOT EXISTS (SELECT 1 FROM dbo.AppVisitFollowUp WHERE VisitID = @Id)
                    INSERT dbo.AppVisitFollowUp (VisitID, AssignedToEmployeeID, FollowUpDateUtc, NextAction) VALUES (@Id, @Emp, @FollowUpDate, @Next);
                """, new
            {
                Id = visitId, Aid = v.AssignmentID, Emp = caller.EmployeeId, At = req.DeviceCheckOutUtc, Now = now, Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude),
                Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters), FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20),
                IsMock = fix?.IsMock, Offline = req.CapturedOffline, Outcome = (byte)req.Outcome, Work = req.WorkCompleted, FollowUp = req.FollowUpRequired,
                FollowUpDate = req.FollowUpDateUtc, Next = req.NextAction, req.Remarks
            }, tx, cancellationToken: ct));
            var (status, warnings) = await EvaluateAsync(cn, tx, visitId, final: true, now, ct);
            await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.VisitCheckOut, req.DeviceCheckOutUtc, s.Clock.LocalDate(req.DeviceCheckOutUtc),
                $"Visit check-out ({req.Outcome})", caller.DeviceId, fix?.Latitude, fix?.Longitude, OwnerType.Visit, visitId, status, req.Evidence.Count, ct);
            return new SubmitResult
            {
                Id = visitId, Status = status, ServerReceivedUtc = now, Warnings = warnings,
                MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Visit, visitId, ct)
            };
        }, ct);
    }

    // ------------------------------------------------------------------ Reads
    private sealed class VisitRow
    {
        public Guid VisitID { get; set; }
        public Guid? AssignmentID { get; set; }
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string? FullName { get; set; }
        public string VisitTypeName { get; set; } = "";
        public string PartyName { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string? Purpose { get; set; }
        public byte Status { get; set; }
        public DateTime? DeviceCheckInUtc { get; set; }
        public DateTime? DeviceCheckOutUtc { get; set; }
        public int? DurationMinutes { get; set; }
        public decimal? CheckInLatitude { get; set; }
        public decimal? CheckInLongitude { get; set; }
        public decimal? CheckOutLatitude { get; set; }
        public decimal? CheckOutLongitude { get; set; }
        public byte? Outcome { get; set; }
        public bool FollowUpRequired { get; set; }
        public byte VerificationStatus { get; set; }
        public byte RiskLevel { get; set; }
        public string? Flags { get; set; }
    }

    private const string VisitSelect = """
        SELECT v.VisitID, v.AssignmentID, v.EmployeeID, e.EmployeeCode, e.FullName, t.VisitTypeName, v.PartyName, v.ContactPerson, v.Purpose, v.Status,
               v.DeviceCheckInUtc, v.DeviceCheckOutUtc, v.DurationMinutes, v.CheckInLatitude, v.CheckInLongitude, v.CheckOutLatitude, v.CheckOutLongitude,
               v.Outcome, v.FollowUpRequired, v.VerificationStatus, v.RiskLevel, v.Flags
        FROM dbo.AppVisitMaster AS v
        JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
        JOIN dbo.AppVisitTypeMaster AS t ON t.VisitTypeID = v.VisitTypeID
        """;

    private static VisitDto Map(VisitRow r) => new()
    {
        VisitId = r.VisitID, AssignmentId = r.AssignmentID, EmployeeCode = r.EmployeeCode, EmployeeName = r.FullName, VisitType = r.VisitTypeName,
        PartyName = r.PartyName, ContactPerson = r.ContactPerson, Purpose = r.Purpose, Status = (VisitStatus)r.Status,
        CheckInUtc = Db.Utc(r.DeviceCheckInUtc), CheckOutUtc = Db.Utc(r.DeviceCheckOutUtc), DurationMinutes = r.DurationMinutes,
        CheckInLatitude = (double?)r.CheckInLatitude, CheckInLongitude = (double?)r.CheckInLongitude,
        CheckOutLatitude = (double?)r.CheckOutLatitude, CheckOutLongitude = (double?)r.CheckOutLongitude,
        Outcome = r.Outcome is null ? null : (VisitOutcome)r.Outcome, FollowUpRequired = r.FollowUpRequired,
        Verification = (VerificationStatus)r.VerificationStatus, Risk = (RiskLevel)r.RiskLevel, Flags = VerificationWriter.FlagList(r.Flags)
    };

    public async Task<IReadOnlyList<VisitDto>> MineAsync(CallerContext caller, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var (from, to) = AttendanceDutyService.Range(fromUtc, toUtc, s.Clock.UtcNow, 31, 92);
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<VisitRow>(new CommandDefinition(VisitSelect + """
             WHERE v.EmployeeID = @me AND ISNULL(v.DeviceCheckInUtc, v.DeviceCreatedUtc) >= @from AND ISNULL(v.DeviceCheckInUtc, v.DeviceCreatedUtc) < @to
             ORDER BY ISNULL(v.DeviceCheckInUtc, v.DeviceCreatedUtc) DESC
            """, new { me = caller.EmployeeId, from, to }, cancellationToken: ct));
        return rows.Select(Map).ToList();
    }

    public async Task<VisitDto> DetailsAsync(CallerContext caller, Guid visitId, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<VisitRow>(new CommandDefinition(VisitSelect + " WHERE v.VisitID = @visitId", new { visitId }, cancellationToken: ct))
                  ?? throw OrientApiException.NotFound("Visit not found.");
        if (row.EmployeeID != caller.EmployeeId)
        {
            await directory.EnsureCanAccessAsync(caller, row.EmployeeID, Permissions.VisitView, ct);
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, row.EmployeeID, "Visit", "AppVisitMaster", visitId.ToString(), caller.IpAddress, null, ct);
        }
        return Map(row);
    }

    private sealed class AssignmentRow
    {
        public Guid AssignmentID { get; set; }
        public int VisitTypeID { get; set; }
        public string VisitTypeName { get; set; } = "";
        public string PartyName { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string? ContactPhone { get; set; }
        public string? Purpose { get; set; }
        public string? LocationText { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public DateTime PlannedDateLocal { get; set; }
        public TimeSpan? PlannedTimeLocal { get; set; }
        public byte Priority { get; set; }
        public string? Instructions { get; set; }
        public string? ExpectedOutcome { get; set; }
        public byte Status { get; set; }
        public Guid? VisitID { get; set; }
    }

    public async Task<IReadOnlyList<VisitAssignmentDto>> AssignedAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var today = s.Clock.TodayLocal();
        var rows = await cn.QueryAsync<AssignmentRow>(new CommandDefinition("""
            SELECT TOP (500) a.AssignmentID, a.VisitTypeID, t.VisitTypeName, a.PartyName, a.ContactPerson, a.ContactPhone, a.Purpose, a.LocationText, a.Latitude, a.Longitude,
                   a.PlannedDateLocal, a.PlannedTimeLocal, a.Priority, a.Instructions, a.ExpectedOutcome, a.Status, a.VisitID
            FROM dbo.AppVisitAssignment AS a JOIN dbo.AppVisitTypeMaster AS t ON t.VisitTypeID = a.VisitTypeID
            WHERE a.AssignedEmployeeID = @me
              AND ((a.Status IN (1, 2, 4) AND a.PlannedDateLocal >= @from) OR (a.PlannedDateLocal >= @today))
            ORDER BY a.PlannedDateLocal, a.PlannedTimeLocal
            """, new { me = caller.EmployeeId, from = today.AddDays(-7), today }, cancellationToken: ct));
        return rows.Select(r => new VisitAssignmentDto
        {
            AssignmentId = r.AssignmentID, VisitTypeId = r.VisitTypeID, VisitType = r.VisitTypeName, PartyName = r.PartyName, ContactPerson = r.ContactPerson,
            ContactPhone = r.ContactPhone, Purpose = r.Purpose, LocationText = r.LocationText, Latitude = (double?)r.Latitude, Longitude = (double?)r.Longitude,
            PlannedDateLocal = DateTime.SpecifyKind(r.PlannedDateLocal.Date, DateTimeKind.Unspecified),
            PlannedTimeLocal = r.PlannedTimeLocal is { } t ? t.ToString(@"hh\:mm") : null, Priority = (VisitPriority)r.Priority,
            Instructions = r.Instructions, ExpectedOutcome = r.ExpectedOutcome, Status = (VisitStatus)r.Status, VisitId = r.VisitID
        }).ToList();
    }

    public async Task<VisitMastersDto> MastersAsync(CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var types = await cn.QueryAsync<MasterItemDto>(new CommandDefinition(
            "SELECT VisitTypeID AS Id, VisitTypeCode AS Code, VisitTypeName AS Name, VisitTypeNameHindi AS NameHindi FROM dbo.AppVisitTypeMaster WHERE IsActive = 1 ORDER BY SortOrder, VisitTypeName",
            cancellationToken: ct));
        var purposes = await cn.QueryAsync<MasterItemDto>(new CommandDefinition(
            "SELECT VisitPurposeID AS Id, PurposeCode AS Code, PurposeName AS Name, PurposeNameHindi AS NameHindi FROM dbo.AppVisitPurposeMaster WHERE IsActive = 1 ORDER BY SortOrder, PurposeName",
            cancellationToken: ct));
        return new VisitMastersDto { VisitTypes = types.ToList(), Purposes = purposes.ToList() };
    }

    // ------------------------------------------------------------------ Supervisor
    public async Task<SubmitResult> PlanAsync(CallerContext caller, VisitPlanRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, s.Clock.TodayLocal());
        var subject = await directory.EnsureCanAccessAsync(caller, req.AssignedEmployeeId, Permissions.VisitPlan, ct);
        if (!subject.IsActive) throw OrientApiException.Validation("assignedEmployeeId", "The employee is inactive.");
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var existing = await cn.RowOrNullAsync<(int AssignedByEmployeeID, byte Status, DateTime CreatedUtc)>(new CommandDefinition(
                "SELECT AssignedByEmployeeID, Status, CreatedUtc FROM dbo.AppVisitAssignment WITH (UPDLOCK, HOLDLOCK) WHERE AssignmentID = @id", new { id = req.AssignmentId }, tx, cancellationToken: ct));
            if (existing is { } e)
            {
                if (e.AssignedByEmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This assignment id is already used.");
                return new SubmitResult { Id = req.AssignmentId, AlreadyExisted = true, Status = VerificationStatus.Received, ServerReceivedUtc = Db.Utc(e.CreatedUtc) };
            }
            if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppVisitTypeMaster WHERE VisitTypeID = @id AND IsActive = 1",
                    new { id = req.VisitTypeId }, tx, cancellationToken: ct)) == 0)
                throw OrientApiException.Validation("visitTypeId", "Unknown or inactive visit type.");
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppVisitAssignment (AssignmentID, AssignedEmployeeID, AssignedByEmployeeID, VisitTypeID, PartyName, ContactPerson, ContactPhone, Purpose,
                    LocationText, Latitude, Longitude, PlannedDateLocal, PlannedTimeLocal, Priority, Instructions, ExpectedOutcome, Status, CreatedUtc)
                VALUES (@Id, @Emp, @By, @TypeId, @Party, @Contact, @Phone, @Purpose, @LocText, @Lat, @Lon, @Date, @Time, @Priority, @Instructions, @Expected, 1, @Now)
                """, new
            {
                Id = req.AssignmentId, Emp = req.AssignedEmployeeId, By = caller.EmployeeId, TypeId = req.VisitTypeId, Party = req.PartyName.Trim(), Contact = req.ContactPerson,
                Phone = req.ContactPhone, req.Purpose, LocText = req.LocationText, Lat = Db.Coord(req.Latitude), Lon = Db.Coord(req.Longitude),
                Date = req.PlannedDateLocal.Date, Time = RequestValidators.ParsePlannedTime(req.PlannedTimeLocal), Priority = (byte)req.Priority,
                req.Instructions, Expected = req.ExpectedOutcome, Now = now
            }, tx, cancellationToken: ct));
            await OpsWriter.NotifyAsync(cn, tx, req.AssignedEmployeeId, "New visit planned",
                $"{req.PartyName.Trim()} on {req.PlannedDateLocal:dd-MMM-yyyy}{(req.PlannedTimeLocal is null ? "" : " " + req.PlannedTimeLocal)}", "VisitPlan", null, null, ct);
            await SqlAuditWriter.WriteAsync(new Application.Abstractions.AuditEntry("VisitPlanned", "AppVisitAssignment", req.AssignmentId.ToString(), caller.EmployeeId,
                NewValues: $"{{\"AssignedEmployeeId\":{req.AssignedEmployeeId}}}", IpAddress: caller.IpAddress, CorrelationId: caller.CorrelationId), cn, tx, ct);
            return new SubmitResult { Id = req.AssignmentId, Status = VerificationStatus.Received, ServerReceivedUtc = now };
        }, ct);
    }

    public Task<SubmitResult> ApproveAsync(CallerContext caller, Guid visitId, ReviewDecisionRequest req, CancellationToken ct) =>
        ReviewService.DecideAsync(s, directory, caller, OwnerType.Visit, visitId, req, Permissions.VisitApprove, ct);
}
