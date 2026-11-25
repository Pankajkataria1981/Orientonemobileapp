using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Leave;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Imaging;
using Orient.Infrastructure.Push;
using Orient.Infrastructure.Security;
using Orient.Infrastructure.Services;

namespace Orient.Infrastructure.Leave;

/// <summary>
/// Leave (design §4, §8). Actor = <see cref="CallerContext"/> with CURRENT permissions (API middleware or
/// <see cref="ActorFactory.ForPortalAsync"/> for the portal; portal decisions supply their own DecisionIntentId).
/// Server authoritative: identity from the actor, rules re-validated with <see cref="LeaveRules"/>/<see cref="LeaveCalculator"/>
/// against the DB (overlaps, monthly limits, holidays, policies), approver resolved from AppLeaveApprovalHierarchy or the
/// n-th manager above ManagerAtSubmit. Every transition writes AppLeaveAudit + AppAuditEvent.
/// </summary>
public sealed class LeaveService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IAuditEventWriter audit,
    IEvidenceStorage storage, IAntivirusScanner av, IOptions<ApiBehaviorOptions> api, PushNotifier push, ILogger<LeaveService> logger)
{
    public const string ValidationCode = "LEAVE_VALIDATION_FAILED";
    public const long MaxAttachmentBytes = 10L * 1024 * 1024;

    // ------------------------------------------------------------------ rows
    private sealed class RequestRow
    {
        public Guid LeaveRequestID { get; set; }
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public string? DepartmentName { get; set; }
        public byte LeaveKind { get; set; }
        public int LeaveTypeID { get; set; }
        public string LeaveTypeName { get; set; } = "";
        public bool TracksBalance { get; set; }
        public int PurposeID { get; set; }
        public string PurposeName { get; set; } = "";
        public bool AttachmentRestricted { get; set; }
        public bool AllowsAttachment { get; set; }
        public byte? MarriageFor { get; set; }
        public DateTime FromDateLocal { get; set; }
        public DateTime ToDateLocal { get; set; }
        public TimeSpan? FromTimeLocal { get; set; }
        public TimeSpan? ToTimeLocal { get; set; }
        public int? DurationMinutes { get; set; }
        public decimal? DayCount { get; set; }
        public decimal? WorkingDayCount { get; set; }
        public string? Remarks { get; set; }
        public byte Status { get; set; }
        public byte CurrentLevel { get; set; }
        public byte RequiredLevels { get; set; }
        public DateTime ApplicationDateLocal { get; set; }
        public DateTime ServerReceivedUtc { get; set; }
        public int? ManagerAtSubmit { get; set; }
        public int? DepartmentAtSubmit { get; set; }
        public DateTime? DecidedUtc { get; set; }
    }

    private const string RequestSelect = """
        SELECT r.LeaveRequestID, r.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, r.LeaveKind, r.LeaveTypeID, t.LeaveTypeName, t.TracksBalance,
               r.PurposeID, p.PurposeName, p.AttachmentRestricted, p.AllowsAttachment, r.MarriageFor, r.FromDateLocal, r.ToDateLocal, r.FromTimeLocal, r.ToTimeLocal,
               r.DurationMinutes, r.DayCount, r.WorkingDayCount, r.Remarks, r.Status, r.CurrentLevel, r.RequiredLevels, r.ApplicationDateLocal,
               r.ServerReceivedUtc, r.ManagerAtSubmit, r.DepartmentAtSubmit, r.DecidedUtc
        FROM dbo.AppLeaveRequest AS r
        JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.EmployeeID
        LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
        JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeID = r.LeaveTypeID
        JOIN dbo.AppLeavePurposeMaster AS p ON p.PurposeID = r.PurposeID
        """;

    private static Task<RequestRow?> LoadAsync(IDbConnection cn, IDbTransaction? tx, Guid id, CancellationToken ct, bool lockRow = false) =>
        cn.QuerySingleOrDefaultAsync<RequestRow>(new CommandDefinition(
            lockRow ? RequestSelect.Replace("FROM dbo.AppLeaveRequest AS r", "FROM dbo.AppLeaveRequest AS r WITH (UPDLOCK, HOLDLOCK)") + " WHERE r.LeaveRequestID = @id"
                    : RequestSelect + " WHERE r.LeaveRequestID = @id", new { id }, tx, cancellationToken: ct));

    private sealed class EmployeeRow
    {
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public string? FullNameHindi { get; set; }
        public int? DepartmentID { get; set; }
        public int? UnitID { get; set; }
        public string? DepartmentName { get; set; }
        public string? Designation { get; set; }
        public int? ManagerEmployeeID { get; set; }
        public string? ManagerName { get; set; }
        public string? ManagerCode { get; set; }
    }

    private static Task<EmployeeRow?> EmployeeAsync(IDbConnection cn, IDbTransaction? tx, int id, CancellationToken ct) =>
        cn.QuerySingleOrDefaultAsync<EmployeeRow>(new CommandDefinition("""
            SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, e.UnitID, d.DepartmentName, e.Designation, e.ManagerEmployeeID,
                   m.FullName AS ManagerName, m.EmployeeCode AS ManagerCode
            FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
            LEFT JOIN dbo.AppEmployee AS m ON m.EmployeeID = e.ManagerEmployeeID
            WHERE e.EmployeeID = @id AND e.IsActive = 1
            """, new { id }, tx, cancellationToken: ct));

    // ------------------------------------------------------------------ settings / calendar
    private async Task<(LeaveRuleSettings Rules, LeaveSettingsDto Dto, IReadOnlyDictionary<string, string> Raw)> SettingsAsync(int employeeId, CancellationToken ct)
    {
        var raw = await settings.GetEffectiveAsync(employeeId, ct);
        var rules = LeaveRuleSettings.FromSettings(raw);
        string S(string k, string d) => raw.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : d;
        bool B(string k, bool d) => raw.TryGetValue(k, out var v) ? (bool.TryParse(v, out var b) ? b : v == "1" || (v != "0" && d)) : d;
        int I(string k, int d) => raw.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : d;
        var dto = new LeaveSettingsDto
        {
            ShortLeaveMaximumHours = rules.ShortLeaveMaximumHours, ShortLeaveMaxPerMonth = rules.ShortLeaveMaxPerMonth, AllowBackdatedShortLeave = rules.AllowBackdatedShortLeave,
            ShortLeaveMinAdvanceMinutes = rules.ShortLeaveMinAdvanceMinutes, ShiftStartTime = LeaveCalculator.FormatTime(rules.ShiftStart),
            ShiftEndTime = LeaveCalculator.FormatTime(rules.ShiftEnd), AllowBackdatedLeave = rules.AllowBackdatedLeave, LeaveMaxBackdatedDays = rules.LeaveMaxBackdatedDays,
            AllowChangeFromDate = rules.AllowChangeFromDate, LeaveBalanceValidationEnabled = B(SettingKeys.LeaveBalanceValidationEnabled, false),
            LeaveHolidayCalculationMode = rules.Mode.ToString(), WeeklyOffDays = S(SettingKeys.WeeklyOffDays, "Sun"),
            AllowWithdrawApproved = B(SettingKeys.AllowWithdrawApproved, true), LeaveApprovalLevels = Math.Clamp(I(SettingKeys.LeaveApprovalLevels, 1), 1, 3)
        };
        return (rules, dto, raw);
    }

    private static async Task<List<HolidayDto>> HolidaysAsync(IDbConnection cn, IDbTransaction? tx, int? departmentId, int? unitId, DateTime from, DateTime to, CancellationToken ct) =>
        (await cn.QueryAsync<HolidayDto>(new CommandDefinition("""
            SELECT HolidayDate AS DateLocal, Name, NameHindi FROM dbo.AppHolidayCalendar
            WHERE IsActive = 1 AND HolidayDate BETWEEN @from AND @to
              AND (DepartmentID IS NULL OR DepartmentID = @departmentId) AND (UnitID IS NULL OR UnitID = @unitId)
            ORDER BY HolidayDate
            """, new { from = from.Date, to = to.Date, departmentId, unitId }, tx, cancellationToken: ct))).ToList();

    private static DateOnly D(DateTime d) => DateOnly.FromDateTime(d);
    private static DateTime Dt(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);

    // ------------------------------------------------------------------ masters
    public async Task<LeaveMastersResponse> MastersAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var me = await EmployeeAsync(cn, null, caller.EmployeeId, ct) ?? throw OrientApiException.NotFound("Employee not found or inactive.");
        var today = clock.TodayLocal();
        var (_, dto, _) = await SettingsAsync(caller.EmployeeId, ct);
        var types = (await cn.QueryAsync<LeaveTypeDto>(new CommandDefinition("""
            SELECT LeaveTypeID AS LeaveTypeId, LeaveTypeCode AS Code, LeaveTypeName AS Name, LeaveTypeNameHindi AS NameHindi, TracksBalance
            FROM dbo.AppLeaveTypeMaster WHERE IsActive = 1 ORDER BY SortOrder, LeaveTypeName
            """, cancellationToken: ct))).ToList();
        var purposes = (await cn.QueryAsync<LeavePurposeDto>(new CommandDefinition("""
            SELECT p.PurposeID AS PurposeId, p.PurposeName AS Name, p.NameHindi, p.DefaultLeaveTypeID AS DefaultLeaveTypeId, p.RequiresEligibility, p.AllowsAttachment,
                   p.AttachmentRestricted, p.ShowMarriageFor, p.SortOrder
            FROM dbo.AppLeavePurposeMaster AS p
            WHERE p.IsActive = 1
              AND (p.RequiresEligibility = 0 OR EXISTS (SELECT 1 FROM dbo.AppLeaveEligibility AS el WHERE el.EmployeeID = @me AND el.PurposeID = p.PurposeID AND el.IsEligible = 1))
            ORDER BY p.SortOrder, p.PurposeName
            """, new { me = caller.EmployeeId }, cancellationToken: ct))).ToList();
        var policies = (await cn.QueryAsync<(int LeaveTypeID, decimal? MaxDaysPerRequest, int? MinAdvanceDays, bool AllowBackdated, int? BackdatedMaxDays, decimal? RequiresAttachmentAfterDays, bool AllowNegativeBalance)>(
            new CommandDefinition("""
                SELECT p.LeaveTypeID, p.MaxDaysPerRequest, p.MinAdvanceDays, p.AllowBackdated, p.BackdatedMaxDays, p.RequiresAttachmentAfterDays, p.AllowNegativeBalance
                FROM dbo.AppLeavePolicy AS p JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeID = p.LeaveTypeID WHERE t.IsActive = 1
                """, cancellationToken: ct)))
            .Select(p => new LeavePolicyDto
            {
                LeaveTypeId = p.LeaveTypeID, MaxDaysPerRequest = p.MaxDaysPerRequest is { } m ? (int)Math.Floor(m) : null, MinAdvanceDays = p.MinAdvanceDays ?? 0,
                AllowBackdated = p.AllowBackdated, BackdatedMaxDays = p.BackdatedMaxDays ?? 0,
                RequiresAttachmentAfterDays = p.RequiresAttachmentAfterDays is { } a ? (int)Math.Ceiling(a) : null, AllowNegativeBalance = p.AllowNegativeBalance
            }).ToList();
        return new LeaveMastersResponse
        {
            Identity = new LeaveIdentityDto
            {
                EmployeeId = me.EmployeeID, EmployeeCode = me.EmployeeCode, FullName = me.FullName, FullNameHindi = me.FullNameHindi, Department = me.DepartmentName,
                Designation = me.Designation, ReportingManagerName = me.ManagerName, ReportingManagerCode = me.ManagerCode
            },
            Types = types, Purposes = purposes,
            Holidays = (await HolidaysAsync(cn, null, me.DepartmentID, me.UnitID, today, today.AddDays(400), ct)).Select(h => h with { DateLocal = h.DateLocal.Date }).ToList(),
            Policies = policies, Settings = dto, TodayLocal = today, ServerTimeUtc = clock.UtcNow
        };
    }

    // ------------------------------------------------------------------ approver resolution
    /// <summary>Approver for <paramref name="level"/>: explicit hierarchy (employee → department → organisation default), else the
    /// level-th manager above ManagerAtSubmit. Null when nobody (active, not the employee) can be resolved (then only leave.admin decides).</summary>
    public static async Task<int?> ResolveApproverAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, int? departmentAtSubmit, int? managerAtSubmit, int level,
        CancellationToken ct)
    {
        var explicitApprover = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("""
            SELECT TOP (1) h.ApproverEmployeeID
            FROM dbo.AppLeaveApprovalHierarchy AS h JOIN dbo.AppEmployee AS a ON a.EmployeeID = h.ApproverEmployeeID AND a.IsActive = 1
            WHERE h.IsActive = 1 AND h.Level = @level AND h.ApproverEmployeeID <> @employeeId
              AND (h.EmployeeID = @employeeId OR (h.EmployeeID IS NULL AND h.DepartmentID = @departmentAtSubmit) OR (h.EmployeeID IS NULL AND h.DepartmentID IS NULL))
            ORDER BY CASE WHEN h.EmployeeID IS NOT NULL THEN 1 WHEN h.DepartmentID IS NOT NULL THEN 2 ELSE 3 END
            """, new { level = (byte)level, employeeId, departmentAtSubmit }, tx, cancellationToken: ct));
        if (explicitApprover is not null) return explicitApprover;
        var current = managerAtSubmit;
        for (var i = 1; i < level && current is not null; i++)
            current = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT ManagerEmployeeID FROM dbo.AppEmployee WHERE EmployeeID = @current",
                new { current }, tx, cancellationToken: ct));
        if (current is null || current == employeeId) return null;
        var active = await cn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT CAST(ISNULL(MAX(CAST(IsActive AS INT)), 0) AS BIT) FROM dbo.AppEmployee WHERE EmployeeID = @current",
            new { current }, tx, cancellationToken: ct));
        return active ? current : null;
    }

    private sealed class PendingRow
    {
        public Guid LeaveRequestID { get; set; }
        public int EmployeeID { get; set; }
        public int? DepartmentAtSubmit { get; set; }
        public int? ManagerAtSubmit { get; set; }
        public byte CurrentLevel { get; set; }
    }

    /// <summary>Pending requests (in the approver's scope) whose current level is to be decided by <paramref name="approverId"/>.</summary>
    private static async Task<List<Guid>> PendingForApproverAsync(IDbConnection cn, int approverId, CancellationToken ct)
    {
        var candidates = await cn.QueryAsync<PendingRow>(new CommandDefinition("""
            SELECT r.LeaveRequestID, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel
            FROM dbo.AppLeaveRequest AS r
            WHERE r.Status = 2 AND r.EmployeeID <> @me
              AND r.EmployeeID IN (SELECT x.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS x)
              AND (r.ManagerAtSubmit = @me OR r.CurrentLevel > 1
                   OR EXISTS (SELECT 1 FROM dbo.AppLeaveApprovalHierarchy AS h WHERE h.ApproverEmployeeID = @me AND h.IsActive = 1))
            """, new { me = approverId }, cancellationToken: ct));
        var result = new List<Guid>();
        foreach (var c in candidates)
            if (await ResolveApproverAsync(cn, null, c.EmployeeID, c.DepartmentAtSubmit, c.ManagerAtSubmit, c.CurrentLevel, ct) == approverId)
                result.Add(c.LeaveRequestID);
        return result;
    }

    /// <summary>Badge for the mobile menu (leave_approvals).</summary>
    public static async Task<int> PendingForApproverCountAsync(IDbConnection cn, int approverId, CancellationToken ct) =>
        (await PendingForApproverAsync(cn, approverId, ct)).Count;

    // ------------------------------------------------------------------ submit
    public async Task<LeaveSubmitResult> SubmitAsync(CallerContext caller, LeaveSubmitRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (!caller.Has(Permissions.LeaveApply)) throw OrientApiException.Forbidden("Permission leave.apply is required.");
        var v = new Application.Validation.ValidationBuilder();
        if (req.LeaveRequestId == Guid.Empty) v.Add("leaveRequestId", "Is required.");
        if (!Enum.IsDefined(req.LeaveKind)) v.Add("leaveKind", "Must be 1 (short) or 2 (full day).");
        if (req.LeaveTypeId <= 0) v.Add("leaveTypeId", "Is required.");
        if (req.PurposeId <= 0) v.Add("purposeId", "Is required.");
        if (req.MarriageFor is { } mf && !Enum.IsDefined(mf)) v.Add("marriageFor", "Must be 1, 2 or 3.");
        if ((req.Remarks?.Length ?? 0) > 1000) v.Add("remarks", "At most 1000 characters.");
        if (req.FromDateLocal == default) v.Add("fromDateLocal", "Is required.");
        v.ThrowIfAny();

        // idempotent replay
        using (var cn0 = await factory.OpenAsync(ct))
        {
            var existing = await LoadAsync(cn0, null, req.LeaveRequestId, ct);
            if (existing is not null) return Replay(existing, caller);
        }

        var now = clock.UtcNow;
        var nowLocal = clock.ToLocal(now);
        var today = D(nowLocal.Date);
        var (rules, setDto, _) = await SettingsAsync(caller.EmployeeId, ct);
        LeaveSubmitResult result;
        List<int> notify = new();
        try
        {
            result = await Db.InTransactionAsync(factory, async (cn, tx) =>
            {
                // serialise submissions of one employee (overlap / monthly-limit races)
                await cn.ExecuteAsync(new CommandDefinition("EXEC sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000",
                    new { res = "orient:leave:emp:" + caller.EmployeeId.ToString(CultureInfo.InvariantCulture) }, tx, cancellationToken: ct));
                var dup = await LoadAsync(cn, tx, req.LeaveRequestId, ct);
                if (dup is not null) return Replay(dup, caller);

                var me = await EmployeeAsync(cn, tx, caller.EmployeeId, ct) ?? throw OrientApiException.NotFound("Employee not found or inactive.");
                var type = await cn.RowOrNullAsync<(int LeaveTypeID, bool TracksBalance, string LeaveTypeCode)>(new CommandDefinition(
                    "SELECT LeaveTypeID, TracksBalance, LeaveTypeCode FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeID = @id AND IsActive = 1", new { id = req.LeaveTypeId }, tx, cancellationToken: ct))
                    ?? throw OrientApiException.Validation("leaveTypeId", "Unknown or inactive leave type.");
                var purpose = await cn.RowOrNullAsync<(int PurposeID, bool RequiresEligibility, bool ShowMarriageFor, bool AllowsAttachment)>(new CommandDefinition(
                    "SELECT PurposeID, RequiresEligibility, ShowMarriageFor, AllowsAttachment FROM dbo.AppLeavePurposeMaster WHERE PurposeID = @id AND IsActive = 1",
                    new { id = req.PurposeId }, tx, cancellationToken: ct)) ?? throw OrientApiException.Validation("purposeId", "Unknown or inactive leave purpose.");
                if (purpose.RequiresEligibility && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                        "SELECT COUNT(*) FROM dbo.AppLeaveEligibility WHERE EmployeeID = @me AND PurposeID = @p AND IsEligible = 1",
                        new { me = caller.EmployeeId, p = req.PurposeId }, tx, cancellationToken: ct)) == 0)
                    throw OrientApiException.Validation("purposeId", "This leave purpose is not available for you.");
                MarriageFor? marriage = purpose.ShowMarriageFor ? req.MarriageFor : null;
                if (purpose.ShowMarriageFor && marriage is null) throw OrientApiException.Validation("marriageFor", "Please choose whose marriage (self, brother or sister).");

                var policy = await cn.RowOrNullAsync<(decimal? MaxDaysPerRequest, int? MinAdvanceDays, bool AllowBackdated, int? BackdatedMaxDays, decimal? RequiresAttachmentAfterDays, bool AllowNegativeBalance)>(
                    new CommandDefinition("SELECT MaxDaysPerRequest, MinAdvanceDays, AllowBackdated, BackdatedMaxDays, RequiresAttachmentAfterDays, AllowNegativeBalance FROM dbo.AppLeavePolicy WHERE LeaveTypeID = @id",
                        new { id = req.LeaveTypeId }, tx, cancellationToken: ct));
                var s = rules;
                if (policy is { } pol)
                    s = s with
                    {
                        MaxDaysPerRequest = pol.MaxDaysPerRequest is { } m ? (int)Math.Floor(m) : null, MinAdvanceDays = pol.MinAdvanceDays ?? 0,
                        PolicyAllowBackdated = pol.AllowBackdated, PolicyBackdatedMaxDays = pol.BackdatedMaxDays,
                        RequiresAttachmentAfterDays = pol.RequiresAttachmentAfterDays is { } a ? (int)Math.Ceiling(a) : null
                    };

                var from = D(req.FromDateLocal.Date);
                var holidays = await HolidaysAsync(cn, tx, me.DepartmentID, me.UnitID, Dt(from).AddDays(-40), Dt(from).AddDays(LeaveCalculator.MaxSpanDays + 40), ct);
                var calendar = LeaveCalendar.FromSettings(setDto.WeeklyOffDays, holidays.Select(h => D(h.DateLocal)));
                var existing = (await cn.QueryAsync<(Guid LeaveRequestID, byte LeaveKind, byte Status, DateTime FromDateLocal, DateTime ToDateLocal, TimeSpan? FromTimeLocal, TimeSpan? ToTimeLocal)>(
                    new CommandDefinition("""
                        SELECT LeaveRequestID, LeaveKind, Status, FromDateLocal, ToDateLocal, FromTimeLocal, ToTimeLocal FROM dbo.AppLeaveRequest
                        WHERE EmployeeID = @me AND Status IN (2, 3, 6) AND ToDateLocal >= @lo AND FromDateLocal <= @hi
                        """, new { me = caller.EmployeeId, lo = Dt(from).AddDays(-40), hi = Dt(from).AddDays(LeaveCalculator.MaxSpanDays + 40) }, tx, cancellationToken: ct)))
                    .Select(x => new ExistingLeave(x.LeaveRequestID, (LeaveKind)x.LeaveKind, (LeaveStatus)x.Status, D(x.FromDateLocal), D(x.ToDateLocal),
                        x.FromTimeLocal is { } ft ? TimeOnly.FromTimeSpan(ft) : null, x.ToTimeLocal is { } tt ? TimeOnly.FromTimeSpan(tt) : null)).ToList();

                LeaveValidationResult val;
                TimeOnly? fromTime = null, toTime = null;
                if (req.LeaveKind == LeaveKind.Short)
                {
                    if (LeaveCalculator.TryParseTime(req.FromTimeLocal, out var f)) fromTime = f;
                    if (LeaveCalculator.TryParseTime(req.ToTimeLocal, out var t)) toTime = t;
                    val = LeaveRules.ValidateShort(from, fromTime, toTime, nowLocal, s, existing, calendar, req.LeaveRequestId,
                        req.ToDateLocal is { } td ? D(td.Date) : null);
                }
                else val = LeaveRules.ValidateFullDay(from, req.DayCount ?? 0, today, calendar, s, existing, req.LeaveRequestId);

                var errors = val.Errors.ToList();
                // Balance: only when validation is enabled AND a balance is maintained for this employee/type/year (no fictitious balances).
                if (val.IsValid && req.LeaveKind == LeaveKind.FullDay && setDto.LeaveBalanceValidationEnabled && type.TracksBalance && policy?.AllowNegativeBalance != true)
                {
                    var available = await AvailableAsync(cn, tx, caller.EmployeeId, req.LeaveTypeId, from.Year, ct);
                    if (available is { } avail && val.ChargeableDays is { } need && need > avail)
                        errors.Add(new LeaveValidationError("LEAVE_INSUFFICIENT_BALANCE", $"Insufficient balance: {need} day(s) requested, {avail:0.##} available."));
                }
                if (errors.Count > 0) throw ValidationFailure(errors);

                var levelsSetting = setDto.LeaveApprovalLevels;
                var required = 1;
                for (var l = 2; l <= levelsSetting; l++)
                    if (await ResolveApproverAsync(cn, tx, caller.EmployeeId, me.DepartmentID, me.ManagerEmployeeID, l, ct) is not null) required = l; else break;
                var approver1 = await ResolveApproverAsync(cn, tx, caller.EmployeeId, me.DepartmentID, me.ManagerEmployeeID, 1, ct);

                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppLeaveRequest (LeaveRequestID, EmployeeID, LeaveKind, LeaveTypeID, PurposeID, MarriageFor, FromDateLocal, ToDateLocal, FromTimeLocal, ToTimeLocal,
                                                DurationMinutes, DayCount, WorkingDayCount, Remarks, Status, CurrentLevel, RequiredLevels, ApplicationDateLocal, DeviceCreatedUtc,
                                                ServerReceivedUtc, DeviceID, ManagerAtSubmit, DepartmentAtSubmit)
                    VALUES (@id, @emp, @kind, @type, @purpose, @marriage, @from, @to, @fromTime, @toTime, @duration, @dayCount, @workingDays, @remarks, 2, 1, @required,
                            @applicationDate, @deviceCreated, @now, @device, @manager, @dept)
                    """, new
                {
                    id = req.LeaveRequestId, emp = caller.EmployeeId, kind = (byte)req.LeaveKind, type = req.LeaveTypeId, purpose = req.PurposeId,
                    marriage = marriage is null ? (byte?)null : (byte)marriage.Value, from = Dt(val.From), to = Dt(val.To),
                    fromTime = fromTime?.ToTimeSpan(), toTime = toTime?.ToTimeSpan(), duration = val.DurationMinutes,
                    dayCount = req.LeaveKind == LeaveKind.FullDay ? (decimal?)val.ChargeableDays : null,
                    workingDays = req.LeaveKind == LeaveKind.FullDay ? (decimal?)val.WorkingDays : null,
                    remarks = Db.Truncate(req.Remarks?.Trim(), 1000), required = (byte)required, applicationDate = Dt(today),
                    deviceCreated = req.DeviceCreatedUtc == default ? (DateTime?)null : req.DeviceCreatedUtc, now,
                    device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null, manager = me.ManagerEmployeeID, dept = me.DepartmentID
                }, tx, cancellationToken: ct));
                await LeaveAuditAsync(cn, tx, req.LeaveRequestId, "Submitted", null, LeaveStatus.PendingApproval, 1, caller, null, ct);
                await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Leave, "LeaveSubmitted", "LeaveRequest", req.LeaveRequestId.ToString()) with
                {
                    NewValue = new { kind = req.LeaveKind.ToString(), typeId = req.LeaveTypeId, purposeId = req.PurposeId, from = Dt(val.From), to = Dt(val.To), days = val.ChargeableDays, minutes = val.DurationMinutes, requiredLevels = required },
                    DeviceEventTimeUtc = req.DeviceCreatedUtc == default ? null : req.DeviceCreatedUtc
                }, cn, tx, ct);
                if (approver1 is { } a1)
                {
                    await OpsWriter.NotifyAsync(cn, tx, a1, "Leave request to approve",
                        $"{me.FullName} ({me.EmployeeCode}) applied for leave {Dt(val.From):dd-MMM-yyyy}" + (val.To != val.From ? $" to {Dt(val.To):dd-MMM-yyyy}" : "") + ".",
                        "Leave", null, req.LeaveRequestId, ct);
                    notify.Add(a1);
                }
                return new LeaveSubmitResult
                {
                    LeaveRequestId = req.LeaveRequestId, AlreadyExisted = false, Status = LeaveStatus.PendingApproval, FromDateLocal = Dt(val.From), ToDateLocal = Dt(val.To),
                    DayCount = req.LeaveKind == LeaveKind.FullDay ? val.ChargeableDays : null, WorkingDayCount = req.LeaveKind == LeaveKind.FullDay ? val.WorkingDays : null,
                    DurationMinutes = val.DurationMinutes, AttachmentRequired = val.AttachmentRequired, ServerReceivedUtc = now,
                    Warnings = approver1 is null ? new[] { "NO_APPROVER_CONFIGURED" } : Array.Empty<string>()
                };
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifierUnique(ex))
        {
            using var cn = await factory.OpenAsync(ct);
            var existing = await LoadAsync(cn, null, req.LeaveRequestId, ct);
            if (existing is null) throw;
            return Replay(existing, caller);
        }
        if (notify.Count > 0)
            await push.NotifyEmployeesAsync(notify, new PushMessage("Leave request to approve", "A leave request is waiting for your approval.", NotificationChannels.Normal,
                new Dictionary<string, string> { ["type"] = "leave", ["leaveRequestId"] = req.LeaveRequestId.ToString() }), ct);
        return result;
    }

    private static bool SqlErrorClassifierUnique(Exception ex) => Core.SqlErrorClassifier.IsUniqueViolation(ex);

    private static LeaveSubmitResult Replay(RequestRow r, CallerContext caller)
    {
        if (r.EmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("A leave request with this id already exists for another employee.");
        return new LeaveSubmitResult
        {
            LeaveRequestId = r.LeaveRequestID, AlreadyExisted = true, Status = (LeaveStatus)r.Status, FromDateLocal = r.FromDateLocal.Date, ToDateLocal = r.ToDateLocal.Date,
            DayCount = r.DayCount, WorkingDayCount = r.WorkingDayCount, DurationMinutes = r.DurationMinutes, ServerReceivedUtc = Db.Utc(r.ServerReceivedUtc)
        };
    }

    private static OrientApiException ValidationFailure(IReadOnlyList<LeaveValidationError> errors) =>
        new(400, ErrorCodes.ValidationFailed, errors[0].Message,
            errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray()),
            new Dictionary<string, object?> { ["leaveErrors"] = errors.Select(e => new LeaveValidationErrorDto { Code = e.Code, Message = e.Message }).ToList() });

    private static async Task<decimal?> AvailableAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, int typeId, int year, CancellationToken ct)
    {
        var opening = await cn.ExecuteScalarAsync<decimal?>(new CommandDefinition(
            "SELECT OpeningDays FROM dbo.AppLeaveBalance WHERE EmployeeID = @employeeId AND LeaveTypeID = @typeId AND PeriodYear = @year",
            new { employeeId, typeId, year = (short)year }, tx, cancellationToken: ct));
        if (opening is null) return null;
        var ledger = await cn.ExecuteScalarAsync<decimal?>(new CommandDefinition(
            "SELECT SUM(Days) FROM dbo.AppLeaveBalanceLedger WHERE EmployeeID = @employeeId AND LeaveTypeID = @typeId AND PeriodYear = @year",
            new { employeeId, typeId, year = (short)year }, tx, cancellationToken: ct)) ?? 0m;
        return opening + ledger;
    }

    private static Task LeaveAuditAsync(IDbConnection cn, IDbTransaction tx, Guid id, string action, LeaveStatus? from, LeaveStatus to, int? level, CallerContext caller,
        string? remarks, CancellationToken ct) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppLeaveAudit (LeaveRequestID, Action, FromStatus, ToStatus, Level, ByEmployeeID, Remarks, DeviceID, IpAddress)
            VALUES (@id, @action, @from, @to, @level, @by, @remarks, @device, @ip)
            """, new
        {
            id, action = Db.Ansi(action, 30), from = from is null ? (byte?)null : (byte)from.Value, to = (byte)to, level = level is null ? (byte?)null : (byte)level.Value,
            by = caller.EmployeeId, remarks = Db.Truncate(remarks, 1000), device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null,
            ip = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45)
        }, tx, cancellationToken: ct));

    // ------------------------------------------------------------------ read
    private sealed class ApprovalRow
    {
        public Guid LeaveRequestID { get; set; }
        public byte Level { get; set; }
        public int ApproverEmployeeID { get; set; }
        public string? ApproverName { get; set; }
        public byte Decision { get; set; }
        public string? Remarks { get; set; }
        public DateTime DecidedUtc { get; set; }
    }

    private sealed class AttachmentRow
    {
        public Guid LeaveAttachmentID { get; set; }
        public Guid LeaveRequestID { get; set; }
        public string? OriginalFileName { get; set; }
        public string ContentType { get; set; } = "";
        public long SizeBytes { get; set; }
        public bool Restricted { get; set; }
        public DateTime UploadedUtc { get; set; }
    }

    private async Task<List<LeaveRequestDto>> MapAsync(IDbConnection cn, List<RequestRow> rows, CallerContext caller, bool includeAttachments, CancellationToken ct)
    {
        if (rows.Count == 0) return new List<LeaveRequestDto>();
        var ids = rows.Select(r => r.LeaveRequestID).ToList();
        var approvals = (await cn.QueryAsync<ApprovalRow>(new CommandDefinition("""
            SELECT a.LeaveRequestID, a.Level, a.ApproverEmployeeID, e.FullName AS ApproverName, a.Decision, a.Remarks, a.DecidedUtc
            FROM dbo.AppLeaveApproval AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.ApproverEmployeeID
            WHERE a.LeaveRequestID IN @ids ORDER BY a.DecidedUtc
            """, new { ids }, cancellationToken: ct))).ToLookup(a => a.LeaveRequestID);
        var attachments = includeAttachments
            ? (await cn.QueryAsync<AttachmentRow>(new CommandDefinition("""
                SELECT LeaveAttachmentID, LeaveRequestID, OriginalFileName, ContentType, SizeBytes, Restricted, UploadedUtc
                FROM dbo.AppLeaveAttachment WHERE LeaveRequestID IN @ids AND DeletedUtc IS NULL ORDER BY UploadedUtc
                """, new { ids }, cancellationToken: ct))).ToLookup(a => a.LeaveRequestID)
            : Enumerable.Empty<AttachmentRow>().ToLookup(a => a.LeaveRequestID);
        var allowWithdrawApproved = await settings.GetBoolAsync(SettingKeys.AllowWithdrawApproved, true, caller.EmployeeId, ct);
        var today = clock.TodayLocal();
        var result = new List<LeaveRequestDto>(rows.Count);
        foreach (var r in rows)
        {
            var own = r.EmployeeID == caller.EmployeeId;
            var status = (LeaveStatus)r.Status;
            var canDecide = !own && status == LeaveStatus.PendingApproval
                && (caller.Has(Permissions.LeaveAdmin)
                    || (caller.Has(Permissions.LeaveApproveTeam) && await ResolveApproverAsync(cn, null, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel, ct) == caller.EmployeeId));
            result.Add(new LeaveRequestDto
            {
                LeaveRequestId = r.LeaveRequestID, EmployeeId = r.EmployeeID, EmployeeCode = r.EmployeeCode, EmployeeName = r.FullName, Department = r.DepartmentName,
                LeaveKind = (LeaveKind)r.LeaveKind, LeaveTypeId = r.LeaveTypeID, LeaveTypeName = r.LeaveTypeName, PurposeId = r.PurposeID, PurposeName = r.PurposeName,
                MarriageFor = r.MarriageFor is null ? null : (MarriageFor)r.MarriageFor, FromDateLocal = r.FromDateLocal.Date, ToDateLocal = r.ToDateLocal.Date,
                FromTimeLocal = r.FromTimeLocal is { } ft ? LeaveCalculator.FormatTime(TimeOnly.FromTimeSpan(ft)) : null,
                ToTimeLocal = r.ToTimeLocal is { } tt ? LeaveCalculator.FormatTime(TimeOnly.FromTimeSpan(tt)) : null,
                DurationMinutes = r.DurationMinutes, DayCount = r.DayCount, WorkingDayCount = r.WorkingDayCount, Remarks = r.Remarks ?? "", Status = status,
                CurrentLevel = r.CurrentLevel, RequiredLevels = r.RequiredLevels, ApplicationDateLocal = r.ApplicationDateLocal.Date, ServerReceivedUtc = Db.Utc(r.ServerReceivedUtc),
                DecidedUtc = Db.Utc(r.DecidedUtc),
                Approvals = approvals[r.LeaveRequestID].Select(a => new LeaveApprovalStepDto
                {
                    Level = a.Level, ApproverEmployeeId = a.ApproverEmployeeID, ApproverName = a.ApproverName, Decision = (LeaveDecision)a.Decision, Remarks = a.Remarks,
                    DecidedUtc = Db.Utc(a.DecidedUtc)
                }).ToList(),
                // Medical (restricted) attachments: only the employee and leave.admin (design §4).
                Attachments = attachments[r.LeaveRequestID].Where(a => !a.Restricted || own || caller.Has(Permissions.LeaveAdmin)).Select(a => new LeaveAttachmentDto
                {
                    AttachmentId = a.LeaveAttachmentID, FileName = a.OriginalFileName ?? "", ContentType = a.ContentType, SizeBytes = a.SizeBytes, Restricted = a.Restricted,
                    UploadedUtc = Db.Utc(a.UploadedUtc)
                }).ToList(),
                CanWithdraw = own && caller.Has(Permissions.LeaveWithdraw) && (status is LeaveStatus.PendingApproval or LeaveStatus.ClarificationRequired
                              || (status == LeaveStatus.Approved && allowWithdrawApproved && r.FromDateLocal.Date > today)),
                CanRespond = own && status == LeaveStatus.ClarificationRequired,
                CanDecide = canDecide
            });
        }
        return result;
    }

    public async Task<IReadOnlyList<LeaveRequestDto>> MineAsync(CallerContext caller, DateTime? fromLocal, DateTime? toLocal, CancellationToken ct)
    {
        var today = clock.TodayLocal();
        var from = (fromLocal ?? today.AddDays(-365)).Date;
        var to = (toLocal ?? today.AddDays(400)).Date;
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<RequestRow>(new CommandDefinition(RequestSelect + """
             WHERE r.EmployeeID = @me AND r.ToDateLocal >= @from AND r.FromDateLocal <= @to ORDER BY r.FromDateLocal DESC, r.RowNo DESC
            """, new { me = caller.EmployeeId, from, to }, cancellationToken: ct))).ToList();
        return await MapAsync(cn, rows, caller, includeAttachments: true, ct);
    }

    /// <summary>Owner, the approver of any level, leave.view.team / leave.approve.team in scope, or leave.admin in scope. Others ⇒ 404.</summary>
    public async Task<LeaveRequestDto> DetailsAsync(CallerContext caller, Guid id, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var r = await LoadAsync(cn, null, id, ct) ?? throw OrientApiException.NotFound("Leave request not found.");
        if (r.EmployeeID != caller.EmployeeId)
        {
            var mayView = caller.HasAny(Permissions.LeaveAdmin, Permissions.LeaveViewTeam, Permissions.LeaveApproveTeam)
                          && await ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, r.EmployeeID, ct);
            if (!mayView) throw OrientApiException.NotFound("Leave request not found.");
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, r.EmployeeID, "LeaveRequest", "AppLeaveRequest", id.ToString(), caller.IpAddress, null, ct);
        }
        return (await MapAsync(cn, new List<RequestRow> { r }, caller, includeAttachments: true, ct))[0];
    }

    // ------------------------------------------------------------------ withdraw / respond
    public async Task<LeaveActionResult> WithdrawAsync(CallerContext caller, Guid id, LeaveWithdrawRequest req, CancellationToken ct)
    {
        if (!caller.Has(Permissions.LeaveWithdraw)) throw OrientApiException.Forbidden("Permission leave.withdraw is required.");
        if ((req?.Reason?.Length ?? 0) > 1000) throw OrientApiException.Validation("reason", "At most 1000 characters.");
        var allowApproved = await settings.GetBoolAsync(SettingKeys.AllowWithdrawApproved, true, caller.EmployeeId, ct);
        var today = clock.TodayLocal();
        return await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var r = await LoadAsync(cn, tx, id, ct, lockRow: true);
            if (r is null || r.EmployeeID != caller.EmployeeId) throw OrientApiException.NotFound("Leave request not found.");
            var status = (LeaveStatus)r.Status;
            if (status == LeaveStatus.Cancelled) return Action(r, true);
            var approvedFuture = status == LeaveStatus.Approved && allowApproved && r.FromDateLocal.Date > today;
            if (status is not (LeaveStatus.PendingApproval or LeaveStatus.ClarificationRequired) && !approvedFuture)
                throw OrientApiException.Conflict(status == LeaveStatus.Approved
                    ? "An approved leave can only be withdrawn before it starts (and when the policy allows it)."
                    : "This leave request can no longer be withdrawn.");
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppLeaveRequest SET Status = 5, UpdatedUtc = SYSUTCDATETIME() WHERE LeaveRequestID = @id", new { id }, tx, cancellationToken: ct));
            if (status == LeaveStatus.Approved)
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID, Reason, CreatedByEmployeeID)
                    SELECT d.EmployeeID, d.LeaveTypeID, d.PeriodYear, -d.Days, 'Reversal', d.LeaveRequestID, N'Leave withdrawn by the employee', @by
                    FROM dbo.AppLeaveBalanceLedger AS d
                    WHERE d.LeaveRequestID = @id AND d.EntryType = 'Debit'
                      AND NOT EXISTS (SELECT 1 FROM dbo.AppLeaveBalanceLedger AS x WHERE x.LeaveRequestID = @id AND x.EntryType = 'Reversal' AND x.PeriodYear = d.PeriodYear)
                    """, new { id, by = caller.EmployeeId }, tx, cancellationToken: ct));
            await LeaveAuditAsync(cn, tx, id, "Withdrawn", status, LeaveStatus.Cancelled, r.CurrentLevel, caller, req?.Reason, ct);
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Leave, "LeaveWithdrawn", "LeaveRequest", id.ToString()) with
            {
                OldValue = new { status = status.ToString() }, NewValue = new { status = LeaveStatus.Cancelled.ToString() },
                DeviceEventTimeUtc = req?.DeviceActionUtc, EventUuid = req?.WithdrawIntentId is { } w && w != Guid.Empty ? w : null
            }, cn, tx, ct);
            r.Status = (byte)LeaveStatus.Cancelled;
            return Action(r, false);
        }, ct);
    }

    private LeaveActionResult Action(RequestRow r, bool already) => new()
    {
        LeaveRequestId = r.LeaveRequestID, AlreadyProcessed = already, Status = (LeaveStatus)r.Status, CurrentLevel = r.CurrentLevel, ServerUtc = clock.UtcNow
    };

    public async Task<LeaveActionResult> RespondAsync(CallerContext caller, Guid id, LeaveRespondRequest req, CancellationToken ct)
    {
        if (!caller.HasAny(Permissions.LeaveApply, Permissions.LeaveOwn)) throw OrientApiException.Forbidden("Permission leave.apply is required.");
        var remarks = req?.Remarks?.Trim() ?? "";
        if (remarks.Length < 3 || remarks.Length > 1000) throw OrientApiException.Validation("remarks", "A reply of 3–1000 characters is required.");
        int? notifyApprover = null;
        var result = await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var r = await LoadAsync(cn, tx, id, ct, lockRow: true);
            if (r is null || r.EmployeeID != caller.EmployeeId) throw OrientApiException.NotFound("Leave request not found.");
            if ((LeaveStatus)r.Status != LeaveStatus.ClarificationRequired)
            {
                var last = await cn.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT TOP (1) Action FROM dbo.AppLeaveAudit WHERE LeaveRequestID = @id ORDER BY LeaveAuditID DESC", new { id }, tx, cancellationToken: ct));
                if (last == "ClarificationResponded") return Action(r, true);
                throw OrientApiException.Conflict("No clarification is pending for this leave request.");
            }
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppLeaveRequest SET Status = 2, UpdatedUtc = SYSUTCDATETIME() WHERE LeaveRequestID = @id", new { id }, tx, cancellationToken: ct));
            await LeaveAuditAsync(cn, tx, id, "ClarificationResponded", LeaveStatus.ClarificationRequired, LeaveStatus.PendingApproval, r.CurrentLevel, caller, remarks, ct);
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Leave, "LeaveClarificationResponded", "LeaveRequest", id.ToString()) with
            {
                DeviceEventTimeUtc = req?.DeviceActionUtc, EventUuid = req?.ResponseIntentId is { } w && w != Guid.Empty ? w : null
            }, cn, tx, ct);
            notifyApprover = await ResolveApproverAsync(cn, tx, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel, ct);
            if (notifyApprover is { } a)
                await OpsWriter.NotifyAsync(cn, tx, a, "Leave clarification received", $"{r.FullName} replied to your clarification request.", "Leave", null, id, ct);
            r.Status = (byte)LeaveStatus.PendingApproval;
            return Action(r, false);
        }, ct);
        if (notifyApprover is { } n)
            await push.NotifyEmployeesAsync(new[] { n }, new PushMessage("Leave clarification received", "An employee replied to your clarification request.",
                NotificationChannels.Normal, new Dictionary<string, string> { ["type"] = "leave", ["leaveRequestId"] = id.ToString() }), ct);
        return result;
    }

    // ------------------------------------------------------------------ attachments
    public async Task<LeaveAttachmentDto> AddAttachmentAsync(CallerContext caller, Guid id, LeaveAttachmentUploadMetadata meta, Stream file, CancellationToken ct)
    {
        if (!caller.Has(Permissions.LeaveApply)) throw OrientApiException.Forbidden("Permission leave.apply is required.");
        if (meta.AttachmentId == Guid.Empty) throw OrientApiException.Validation("attachmentId", "Is required.");
        var declared = Application.Evidence.EvidencePolicy.NormalizeSha256(meta.Sha256);
        if (!Application.Evidence.EvidencePolicy.IsSha256Hex(declared)) throw OrientApiException.Validation("sha256", "Must be a 64-character hex SHA-256.");

        RequestRow r;
        using (var cn = await factory.OpenAsync(ct))
        {
            r = await LoadAsync(cn, null, id, ct) ?? throw OrientApiException.NotFound("Leave request not found.");
            if (r.EmployeeID != caller.EmployeeId) throw OrientApiException.NotFound("Leave request not found.");
            var existing = await cn.QuerySingleOrDefaultAsync<AttachmentRow>(new CommandDefinition("""
                SELECT LeaveAttachmentID, LeaveRequestID, OriginalFileName, ContentType, SizeBytes, Restricted, UploadedUtc FROM dbo.AppLeaveAttachment WHERE LeaveAttachmentID = @aid
                """, new { aid = meta.AttachmentId }, cancellationToken: ct));
            if (existing is not null)
            {
                if (existing.LeaveRequestID != id) throw OrientApiException.Conflict("This attachment id is already used by another request.");
                return new LeaveAttachmentDto { AttachmentId = existing.LeaveAttachmentID, FileName = existing.OriginalFileName ?? "", ContentType = existing.ContentType, SizeBytes = existing.SizeBytes, Restricted = existing.Restricted, UploadedUtc = Db.Utc(existing.UploadedUtc) };
            }
        }
        if (!r.AllowsAttachment) throw OrientApiException.Validation("file", "This leave purpose does not take attachments.");
        if ((LeaveStatus)r.Status is LeaveStatus.Cancelled or LeaveStatus.Rejected) throw OrientApiException.Conflict("Attachments cannot be added to a closed request.");

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > MaxAttachmentBytes) throw new OrientApiException(413, ErrorCodes.EvidenceTooLarge, $"The file exceeds {MaxAttachmentBytes / (1024 * 1024)} MB.");
            }
            bytes = ms.ToArray();
        }
        if (bytes.Length == 0) throw new OrientApiException(400, ErrorCodes.EvidenceInvalidFile, "The file is empty.");
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (actual != declared) throw new OrientApiException(400, ErrorCodes.EvidenceHashMismatch, "The SHA-256 of the received bytes does not match the declared hash.",
            extensions: new Dictionary<string, object?> { ["receivedSha256"] = actual });
        var type = ImageAnalyzer.DetectType(bytes);
        if (type is DetectedFileType.Jpeg or DetectedFileType.Png)
        {
            var inspection = ImageAnalyzer.Inspect(bytes, maxDimension: 1600);
            if (!inspection.IsValid) throw await RejectAsync(caller, id, inspection.Error ?? "Undecodable image", ct);
        }
        else if (type == DetectedFileType.Pdf)
        {
            if (!ImageAnalyzer.IsPdfSafe(bytes)) throw await RejectAsync(caller, id, "PDF contains active content (JavaScript, actions or embedded files).", ct);
        }
        else throw await RejectAsync(caller, id, $"File type {type} is not allowed (JPEG, PNG or PDF only).", ct);
        if (av.Enabled)
        {
            var scan = await av.ScanAsync(bytes, ct);
            if (scan == AvScanResult.Infected) throw await RejectAsync(caller, id, "Antivirus detected a threat.", ct);
            if (scan == AvScanResult.Error && api.Value.AvScanFailClosed) throw new OrientApiException(503, ErrorCodes.ServerError, "The antivirus scanner is unavailable. Please retry later.");
        }
        var ext = type switch { DetectedFileType.Jpeg => ".jpg", DetectedFileType.Png => ".png", _ => ".pdf" };
        var contentType = type switch { DetectedFileType.Jpeg => "image/jpeg", DetectedFileType.Png => "image/png", _ => "application/pdf" };
        var now = clock.UtcNow;
        StoredEvidence stored;
        using (var ms = new MemoryStream(bytes, writable: false))
            stored = await storage.SaveNamedAsync(Path.Combine("leave", now.ToString("yyyy", CultureInfo.InvariantCulture), now.ToString("MM", CultureInfo.InvariantCulture)),
                meta.AttachmentId.ToString("N") + ext, ms, ct);
        if (stored.Sha256 != actual) throw new InvalidOperationException("Leave attachment write verification failed.");
        var safeName = Db.Truncate(Path.GetFileName(meta.FileName ?? "").Replace("\\", "").Replace("/", ""), 260);
        try
        {
            await Db.InTransactionAsync(factory, async (cn, tx) =>
            {
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppLeaveAttachment (LeaveAttachmentID, LeaveRequestID, EmployeeID, StoragePath, Sha256, SizeBytes, ContentType, OriginalFileName, Restricted, UploadedByEmployeeID)
                    VALUES (@aid, @id, @emp, @path, @sha, @size, @ct, @name, @restricted, @emp)
                    """, new
                {
                    aid = meta.AttachmentId, id, emp = caller.EmployeeId, path = stored.RelativePath, sha = Db.Ansi(actual, 64, true), size = (long)bytes.Length,
                    ct = Db.Ansi(contentType, 100), name = safeName, restricted = r.AttachmentRestricted
                }, tx, cancellationToken: ct));
                await LeaveAuditAsync(cn, tx, id, "AttachmentAdded", (LeaveStatus)r.Status, (LeaveStatus)r.Status, r.CurrentLevel, caller, null, ct);
                // Never the content; for restricted (medical) files not even the file name.
                await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Leave, "LeaveAttachmentAdded", "LeaveAttachment", meta.AttachmentId.ToString()) with
                {
                    NewValue = new { leaveRequestId = id, contentType, sizeBytes = bytes.Length, restricted = r.AttachmentRestricted }
                }, cn, tx, ct);
                return 0;
            }, ct);
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex)) { /* raced replay: the row exists */ }
        return new LeaveAttachmentDto { AttachmentId = meta.AttachmentId, FileName = safeName ?? "", ContentType = contentType, SizeBytes = bytes.Length, Restricted = r.AttachmentRestricted, UploadedUtc = now };
    }

    private async Task<OrientApiException> RejectAsync(CallerContext caller, Guid id, string reason, CancellationToken ct)
    {
        try
        {
            using var cn = await factory.OpenAsync(ct);
            await OpsWriter.SecurityEventAsync(cn, null, "LEAVE_ATTACHMENT_REJECTED", AlertSeverity.Warning, caller.EmployeeId, caller.IsMobileSession() ? caller.DeviceId : null,
                caller.IpAddress, caller.CorrelationId, $"{id}: {reason}", ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not write security event"); }
        return new OrientApiException(400, ErrorCodes.EvidenceInvalidFile, reason);
    }

    // ------------------------------------------------------------------ approvals
    public async Task<IReadOnlyList<LeaveRequestDto>> ApprovalsAsync(CallerContext caller, CancellationToken ct)
    {
        if (!caller.HasAny(Permissions.LeaveApproveTeam, Permissions.LeaveAdmin)) throw OrientApiException.Forbidden("Permission leave.approve.team is required.");
        using var cn = await factory.OpenAsync(ct);
        var ids = caller.Has(Permissions.LeaveApproveTeam) ? await PendingForApproverAsync(cn, caller.EmployeeId, ct) : new List<Guid>();
        if (caller.Has(Permissions.LeaveAdmin))
            ids.AddRange(await cn.QueryAsync<Guid>(new CommandDefinition("""
                SELECT TOP (500) r.LeaveRequestID FROM dbo.AppLeaveRequest AS r
                WHERE r.Status = 2 AND r.EmployeeID <> @me AND r.EmployeeID IN (SELECT x.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS x)
                ORDER BY r.ServerReceivedUtc
                """, new { me = caller.EmployeeId }, cancellationToken: ct)));
        ids = ids.Distinct().ToList();
        if (ids.Count == 0) return Array.Empty<LeaveRequestDto>();
        var rows = (await cn.QueryAsync<RequestRow>(new CommandDefinition(RequestSelect + " WHERE r.LeaveRequestID IN @ids ORDER BY r.ServerReceivedUtc",
            new { ids }, cancellationToken: ct))).ToList();
        return await MapAsync(cn, rows, caller, includeAttachments: true, ct);
    }

    public async Task<LeaveActionResult> DecideAsync(CallerContext caller, Guid id, LeaveDecisionRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (req.DecisionIntentId == Guid.Empty) throw OrientApiException.Validation("decisionIntentId", "Is required.");
        if (!Enum.IsDefined(req.Decision)) throw OrientApiException.Validation("decision", "Unknown decision.");
        var remarks = req.Remarks?.Trim() ?? "";
        if (remarks.Length > 1000) throw OrientApiException.Validation("remarks", "At most 1000 characters.");
        if (req.Decision != LeaveDecision.Approve && remarks.Length < 3) throw OrientApiException.Validation("remarks", "Remarks (at least 3 characters) are required for this decision.");
        if (!caller.HasAny(Permissions.LeaveApproveTeam, Permissions.LeaveAdmin)) throw OrientApiException.Forbidden("Permission leave.approve.team is required.");

        // idempotent replay of the same intent
        using (var cn0 = await factory.OpenAsync(ct))
        {
            var prior = await cn0.RowOrNullAsync<(Guid LeaveRequestID, int ApproverEmployeeID)>(new CommandDefinition(
                "SELECT LeaveRequestID, ApproverEmployeeID FROM dbo.AppLeaveApproval WHERE DecisionIntentID = @intent", new { intent = req.DecisionIntentId }, cancellationToken: ct));
            if (prior is { } p)
            {
                if (p.LeaveRequestID != id || p.ApproverEmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This decision id was already used for another decision.");
                var cur = await LoadAsync(cn0, null, id, ct) ?? throw OrientApiException.NotFound("Leave request not found.");
                return Action(cur, true);
            }
        }

        var notifyEmployee = 0;
        int? notifyNext = null;
        string? title = null;
        LeaveActionResult result;
        try
        {
            result = await Db.InTransactionAsync(factory, async (cn, tx) =>
            {
                var r = await LoadAsync(cn, tx, id, ct, lockRow: true) ?? throw OrientApiException.NotFound("Leave request not found.");
                if (r.EmployeeID == caller.EmployeeId) throw OrientApiException.Forbidden("You cannot decide on your own leave request.");
                var inScope = await ScopeSql.CanSeeAsync(cn, tx, caller.EmployeeId, r.EmployeeID, ct);
                if (!inScope) throw OrientApiException.NotFound("Leave request not found.");
                var status = (LeaveStatus)r.Status;
                var approver = await ResolveApproverAsync(cn, tx, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, r.CurrentLevel, ct);
                var isApprover = approver == caller.EmployeeId && caller.Has(Permissions.LeaveApproveTeam);
                var isHr = caller.Has(Permissions.LeaveAdmin);

                var decision = req.Decision;
                if (decision is LeaveDecision.HrOverrideApprove or LeaveDecision.HrOverrideReject)
                {
                    if (!isHr) throw OrientApiException.Forbidden("HR override requires leave.admin.");
                }
                else if (!isApprover)
                {
                    if (!isHr) throw OrientApiException.Forbidden("You are not the approver for the current level of this request.");
                    if (decision == LeaveDecision.Approve) decision = LeaveDecision.HrOverrideApprove;
                    else if (decision == LeaveDecision.Reject) decision = LeaveDecision.HrOverrideReject;
                    if (decision != LeaveDecision.Clarify && remarks.Length < 3)
                        throw OrientApiException.Validation("remarks", "An HR override requires remarks.");
                }
                var hrOverride = decision is LeaveDecision.HrOverrideApprove or LeaveDecision.HrOverrideReject;
                if (status != LeaveStatus.PendingApproval && !(hrOverride && status == LeaveStatus.ClarificationRequired))
                    throw OrientApiException.Conflict($"This request is {status} and cannot be decided now.");

                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppLeaveApproval (LeaveRequestID, Level, ApproverEmployeeID, Decision, Remarks, DecisionIntentID, DeviceDecisionUtc, DeviceID, IpAddress)
                    VALUES (@id, @level, @by, @decision, @remarks, @intent, @deviceUtc, @device, @ip)
                    """, new
                {
                    id, level = r.CurrentLevel, by = caller.EmployeeId, decision = (byte)decision, remarks = remarks.Length == 0 ? null : remarks, intent = req.DecisionIntentId,
                    deviceUtc = req.DeviceDecisionUtc, device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null, ip = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45)
                }, tx, cancellationToken: ct));

                LeaveStatus newStatus;
                var newLevel = r.CurrentLevel;
                string action;
                if (decision == LeaveDecision.Approve && r.CurrentLevel < r.RequiredLevels)
                {
                    newStatus = LeaveStatus.PendingApproval;
                    newLevel = (byte)(r.CurrentLevel + 1);
                    action = "LevelApproved";
                }
                else if (decision is LeaveDecision.Approve or LeaveDecision.HrOverrideApprove)
                {
                    newStatus = LeaveStatus.Approved;
                    action = decision == LeaveDecision.Approve ? "Approved" : "HrOverrideApproved";
                }
                else if (decision is LeaveDecision.Reject or LeaveDecision.HrOverrideReject)
                {
                    newStatus = LeaveStatus.Rejected;
                    action = decision == LeaveDecision.Reject ? "Rejected" : "HrOverrideRejected";
                }
                else
                {
                    newStatus = LeaveStatus.ClarificationRequired;
                    action = "ClarificationRequested";
                }
                var final = newStatus is LeaveStatus.Approved or LeaveStatus.Rejected;
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppLeaveRequest SET Status = @status, CurrentLevel = @level, DecidedUtc = CASE WHEN @final = 1 THEN SYSUTCDATETIME() ELSE DecidedUtc END,
                           UpdatedUtc = SYSUTCDATETIME()
                    WHERE LeaveRequestID = @id AND Status = @expected AND CurrentLevel = @expectedLevel
                    """, new { status = (byte)newStatus, level = newLevel, final, id, expected = r.Status, expectedLevel = r.CurrentLevel }, tx, cancellationToken: ct));
                if (newStatus == LeaveStatus.Approved && r.TracksBalance && r.LeaveKind == (byte)LeaveKind.FullDay)
                    await DebitAsync(cn, tx, r, caller, ct);
                await LeaveAuditAsync(cn, tx, id, action, status, newStatus, r.CurrentLevel, caller, remarks.Length == 0 ? null : remarks, ct);
                await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Leave, hrOverride ? "LeaveHrOverride" : "LeaveDecision", "LeaveRequest", id.ToString(),
                    severity: hrOverride ? AuditEventSeverity.Warning : AuditEventSeverity.Info) with
                {
                    OldValue = new { status = status.ToString(), level = r.CurrentLevel },
                    NewValue = new { status = newStatus.ToString(), level = newLevel, decision = decision.ToString(), hrOverride },
                    DeviceEventTimeUtc = req.DeviceDecisionUtc, Metadata = new { decisionIntentId = req.DecisionIntentId, employeeId = r.EmployeeID }
                }, cn, tx, ct);

                title = newStatus switch
                {
                    LeaveStatus.Approved => "Leave approved",
                    LeaveStatus.Rejected => "Leave rejected",
                    LeaveStatus.ClarificationRequired => "Clarification requested for your leave",
                    _ => "Leave approved at level " + r.CurrentLevel.ToString(CultureInfo.InvariantCulture)
                };
                await OpsWriter.NotifyAsync(cn, tx, r.EmployeeID, title, $"{r.FromDateLocal:dd-MMM-yyyy}: {title}." + (remarks.Length > 0 ? " Remarks: " + Db.Truncate(remarks, 300) : ""),
                    "Leave", null, id, ct);
                notifyEmployee = r.EmployeeID;
                if (action == "LevelApproved")
                {
                    notifyNext = await ResolveApproverAsync(cn, tx, r.EmployeeID, r.DepartmentAtSubmit, r.ManagerAtSubmit, newLevel, ct);
                    if (notifyNext is { } n)
                        await OpsWriter.NotifyAsync(cn, tx, n, "Leave request to approve", $"{r.FullName} ({r.EmployeeCode}): level {newLevel} approval needed.", "Leave", null, id, ct);
                }
                r.Status = (byte)newStatus;
                r.CurrentLevel = newLevel;
                return Action(r, false);
            }, ct);
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex))
        {
            using var cn = await factory.OpenAsync(ct);
            var prior = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT ApproverEmployeeID FROM dbo.AppLeaveApproval WHERE DecisionIntentID = @intent AND LeaveRequestID = @id", new { intent = req.DecisionIntentId, id }, cancellationToken: ct));
            var cur = await LoadAsync(cn, null, id, ct) ?? throw OrientApiException.NotFound("Leave request not found.");
            if (prior == caller.EmployeeId) return Action(cur, true);
            throw OrientApiException.Conflict("This level of the request was already decided.");
        }
        await push.NotifyEmployeesAsync(new[] { notifyEmployee }, new PushMessage(title ?? "Leave update", "Your leave request was updated.", NotificationChannels.Normal,
            new Dictionary<string, string> { ["type"] = "leave", ["leaveRequestId"] = id.ToString() }), ct);
        if (notifyNext is { } next)
            await push.NotifyEmployeesAsync(new[] { next }, new PushMessage("Leave request to approve", "A leave request is waiting for your approval.", NotificationChannels.Normal,
                new Dictionary<string, string> { ["type"] = "leave", ["leaveRequestId"] = id.ToString() }), ct);
        return result;
    }

    /// <summary>Debit once per request and period year (filtered unique index ⇒ no double deduction).</summary>
    private async Task DebitAsync(IDbConnection cn, IDbTransaction tx, RequestRow r, CallerContext caller, CancellationToken ct)
    {
        var from = D(r.FromDateLocal.Date);
        var to = D(r.ToDateLocal.Date);
        var perYear = new Dictionary<int, decimal>();
        if (from.Year == to.Year) perYear[from.Year] = r.DayCount ?? 0;
        else
        {
            var emp = await EmployeeAsync(cn, tx, r.EmployeeID, ct);
            var (rules, dto, _) = await SettingsAsync(r.EmployeeID, ct);
            var holidays = await HolidaysAsync(cn, tx, emp?.DepartmentID, emp?.UnitID, r.FromDateLocal, r.ToDateLocal, ct);
            var cal = LeaveCalendar.FromSettings(dto.WeeklyOffDays, holidays.Select(h => D(h.DateLocal)));
            for (var y = from.Year; y <= to.Year; y++)
            {
                var a = y == from.Year ? from : new DateOnly(y, 1, 1);
                var b = y == to.Year ? to : new DateOnly(y, 12, 31);
                perYear[y] = LeaveCalculator.ChargeableDays(a, b, rules.Mode, cal);
            }
        }
        foreach (var (year, days) in perYear.Where(kv => kv.Value > 0))
            await cn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM dbo.AppLeaveBalanceLedger WHERE LeaveRequestID = @id AND EntryType = 'Debit' AND PeriodYear = @year)
                    INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID, Reason, CreatedByEmployeeID)
                    VALUES (@emp, @type, @year, @days, 'Debit', @id, N'Leave approved', @by)
                """, new { id = r.LeaveRequestID, year = (short)year, emp = r.EmployeeID, type = r.LeaveTypeID, days = -days, by = caller.EmployeeId }, tx, cancellationToken: ct));
    }

    // ------------------------------------------------------------------ balance / team
    public async Task<LeaveBalanceResponse> BalanceAsync(CallerContext caller, int? year, CancellationToken ct)
    {
        var y = year ?? clock.TodayLocal().Year;
        using var cn = await factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int LeaveTypeID, string LeaveTypeCode, string LeaveTypeName, decimal? OpeningDays, string? Source, decimal? Ledger, decimal? Used, decimal? Pending)>(
            new CommandDefinition("""
                SELECT t.LeaveTypeID, t.LeaveTypeCode, t.LeaveTypeName, b.OpeningDays, b.Source,
                       (SELECT SUM(l.Days) FROM dbo.AppLeaveBalanceLedger AS l WHERE l.EmployeeID = @me AND l.LeaveTypeID = t.LeaveTypeID AND l.PeriodYear = @y) AS Ledger,
                       (SELECT -SUM(l.Days) FROM dbo.AppLeaveBalanceLedger AS l WHERE l.EmployeeID = @me AND l.LeaveTypeID = t.LeaveTypeID AND l.PeriodYear = @y
                               AND l.EntryType IN ('Debit', 'Reversal')) AS Used,
                       (SELECT SUM(r.DayCount) FROM dbo.AppLeaveRequest AS r WHERE r.EmployeeID = @me AND r.LeaveTypeID = t.LeaveTypeID AND r.Status IN (2, 6)
                               AND YEAR(r.FromDateLocal) = @y) AS Pending
                FROM dbo.AppLeaveTypeMaster AS t
                LEFT JOIN dbo.AppLeaveBalance AS b ON b.EmployeeID = @me AND b.LeaveTypeID = t.LeaveTypeID AND b.PeriodYear = @y
                WHERE t.IsActive = 1 AND t.TracksBalance = 1
                ORDER BY t.SortOrder
                """, new { me = caller.EmployeeId, y = (short)y }, cancellationToken: ct));
        return new LeaveBalanceResponse
        {
            ValidationEnabled = await settings.GetBoolAsync(SettingKeys.LeaveBalanceValidationEnabled, false, caller.EmployeeId, ct),
            Items = rows.Select(r => new LeaveBalanceDto
            {
                LeaveTypeId = r.LeaveTypeID, Code = r.LeaveTypeCode, Name = r.LeaveTypeName, PeriodYear = y,
                // No balance row = not maintained: never a fictitious value.
                Opening = r.OpeningDays, Used = r.OpeningDays is null ? null : r.Used ?? 0, Pending = r.Pending ?? 0,
                Available = r.OpeningDays is null ? null : r.OpeningDays + (r.Ledger ?? 0), Source = r.Source
            }).ToList()
        };
    }

    public async Task<IReadOnlyList<LeaveRequestDto>> TeamAsync(CallerContext caller, DateTime? fromLocal, DateTime? toLocal, CancellationToken ct)
    {
        if (!caller.Has(Permissions.LeaveViewTeam)) throw OrientApiException.Forbidden("Permission leave.view.team is required.");
        var today = clock.TodayLocal();
        var from = (fromLocal ?? today.AddDays(-7)).Date;
        var to = (toLocal ?? today.AddDays(30)).Date;
        if (to < from || (to - from).TotalDays > 366) throw OrientApiException.Validation("from", "Invalid range (max 366 days).");
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<RequestRow>(new CommandDefinition(RequestSelect + """
             WHERE r.EmployeeID <> @me AND r.EmployeeID IN (SELECT x.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS x)
               AND r.Status IN (2, 3, 6) AND r.ToDateLocal >= @from AND r.FromDateLocal <= @to
             ORDER BY r.FromDateLocal, e.FullName
            """, new { me = caller.EmployeeId, from, to }, cancellationToken: ct))).ToList();
        if (rows.Count > 0)
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, null, "LeaveTeam", "AppLeaveRequest", null, caller.IpAddress, $"{from:yyyy-MM-dd}..{to:yyyy-MM-dd}: {rows.Count} requests", ct);
        // Team view: no attachments (medical documents never leave the employee/HR circle).
        return await MapAsync(cn, rows, caller, includeAttachments: false, ct);
    }
}
