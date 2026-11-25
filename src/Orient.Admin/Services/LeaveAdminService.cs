using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

// ------------------------------------------------------------------ read / form models
public sealed class LeaveFilter : ListQuery
{
    public byte? Status { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public string? Search { get; set; }
}

public sealed class LeaveListRow
{
    public Guid LeaveRequestID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public byte LeaveKind { get; set; }
    public string LeaveTypeName { get; set; } = "";
    public string PurposeName { get; set; } = "";
    public DateTime FromDateLocal { get; set; }
    public DateTime ToDateLocal { get; set; }
    public TimeSpan? FromTimeLocal { get; set; }
    public TimeSpan? ToTimeLocal { get; set; }
    public decimal? DayCount { get; set; }
    public byte Status { get; set; }
    public byte CurrentLevel { get; set; }
    public byte RequiredLevels { get; set; }
    public DateTime ServerReceivedUtc { get; set; }
    public int Attachments { get; set; }
    public int Total { get; set; }
}

public sealed class LeaveTypeForm
{
    public int? LeaveTypeID { get; set; }
    [Required, StringLength(10), RegularExpression("^[A-Za-z0-9_]+$")] public string LeaveTypeCode { get; set; } = "";
    [Required, StringLength(100)] public string LeaveTypeName { get; set; } = "";
    [StringLength(100)] public string? LeaveTypeNameHindi { get; set; }
    public bool TracksBalance { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class LeavePurposeForm
{
    public int? PurposeID { get; set; }
    [Required, StringLength(20), RegularExpression("^[A-Za-z0-9_]+$")] public string PurposeCode { get; set; } = "";
    [Required, StringLength(100)] public string PurposeName { get; set; } = "";
    [StringLength(100)] public string? NameHindi { get; set; }
    public int? DefaultLeaveTypeID { get; set; }
    public bool RequiresEligibility { get; set; }
    public bool AllowsAttachment { get; set; }
    public bool AttachmentRestricted { get; set; }
    public bool ShowMarriageFor { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class LeavePolicyForm
{
    public int LeaveTypeID { get; set; }
    public string? LeaveTypeName { get; set; }
    [Range(0.5, 365)] public decimal? MaxDaysPerRequest { get; set; }
    [Range(0, 365)] public int? MinAdvanceDays { get; set; }
    public bool AllowBackdated { get; set; }
    [Range(0, 365)] public int? BackdatedMaxDays { get; set; }
    [Range(0.5, 365)] public decimal? RequiresAttachmentAfterDays { get; set; }
    public bool AllowNegativeBalance { get; set; }
    public bool Exists { get; set; }
}

public sealed class HolidayForm
{
    public int? HolidayID { get; set; }
    [Required] public DateTime? HolidayDate { get; set; }
    [Required, StringLength(150)] public string Name { get; set; } = "";
    [StringLength(150)] public string? NameHindi { get; set; }
    public int? DepartmentID { get; set; }
    public int? UnitID { get; set; }
    public bool IsActive { get; set; } = true;
    public string? DepartmentName { get; set; }
    public string? UnitName { get; set; }
}

public sealed class EligibilityRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int PurposeID { get; set; }
    public string PurposeName { get; set; } = "";
    public bool IsEligible { get; set; }
    public string? SetBy { get; set; }
    public DateTime SetUtc { get; set; }
    public string? Remarks { get; set; }
}

public sealed class HierarchyRow
{
    public int LeaveApprovalHierarchyID { get; set; }
    public int? EmployeeID { get; set; }
    public string? EmployeeName { get; set; }
    public int? DepartmentID { get; set; }
    public string? DepartmentName { get; set; }
    public byte Level { get; set; }
    public int ApproverEmployeeID { get; set; }
    public string ApproverName { get; set; } = "";
    public bool ApproverActive { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class BalanceRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public int LeaveTypeID { get; set; }
    public string LeaveTypeCode { get; set; } = "";
    public short PeriodYear { get; set; }
    public decimal OpeningDays { get; set; }
    public string Source { get; set; } = "HR";
    public decimal Adjustments { get; set; }
    public decimal Used { get; set; }
    public decimal Available { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public int Total { get; set; }
}

public sealed class LedgerRow
{
    public long EntryID { get; set; }
    public string LeaveTypeCode { get; set; } = "";
    public short PeriodYear { get; set; }
    public decimal Days { get; set; }
    public string EntryType { get; set; } = "";
    public Guid? LeaveRequestID { get; set; }
    public string? Reason { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed record BalanceImportLine(int Line, string Text, string Outcome, string? Details);

public sealed record LeaveAttachmentFile(Stream Content, string ContentType, string FileName);

/// <summary>
/// Leave administration for the portal (design §4, §10): scoped request list, attachment download (restricted/medical files only
/// for leave.admin, audited), masters (types, purposes, policies, holidays, eligibility, approval hierarchy) and balances
/// (opening per year + ledger 'Opening'/'Adjustment'; CSV import). Decisions themselves go through the shared LeaveService.
/// <para>Balances are never invented: a balance exists only when HR sets / imports one. Ledger rule (LeaveService.BalanceAsync):
/// Available = AppLeaveBalance.OpeningDays + SUM(ledger.Days). An 'Opening' ledger row therefore records the change of the opening
/// value for the history (Days = 0, old → new in Reason) and never changes the arithmetic; 'Adjustment' rows carry ± days.</para>
/// </summary>
public sealed class LeaveAdminService(Db db, PortalAudit audit, ICurrentUser me, IScopeResolver scopes, IEvidenceStorage storage,
    IAuditEventWriter events, PortalActor actor, DataAccessLogger accessLog)
{
    // ------------------------------------------------------------------ requests
    public async Task<PagedList<LeaveListRow>> RequestsAsync(LeaveFilter f, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<LeaveListRow>(new CommandDefinition($@"
SELECT r.LeaveRequestID, r.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, r.LeaveKind, t.LeaveTypeName, p.PurposeName,
       r.FromDateLocal, r.ToDateLocal, r.FromTimeLocal, r.ToTimeLocal, r.DayCount, r.Status, r.CurrentLevel, r.RequiredLevels, r.ServerReceivedUtc,
       (SELECT COUNT(*) FROM dbo.AppLeaveAttachment AS a WHERE a.LeaveRequestID = r.LeaveRequestID AND a.DeletedUtc IS NULL) AS Attachments,
       COUNT(*) OVER () AS Total
FROM dbo.AppLeaveRequest AS r
JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeID = r.LeaveTypeID
JOIN dbo.AppLeavePurposeMaster AS p ON p.PurposeID = r.PurposeID
WHERE {ScopeSql.Accessible("r.EmployeeID", "me")}
  AND (@status IS NULL OR r.Status = @status)
  AND (@from IS NULL OR r.ToDateLocal >= @from) AND (@to IS NULL OR r.FromDateLocal <= @to)
  AND (@departmentId IS NULL OR e.DepartmentID = @departmentId)
  AND (@employeeId IS NULL OR r.EmployeeID = @employeeId)
  AND (@search IS NULL OR e.FullName LIKE @search OR e.EmployeeCode LIKE @search)
ORDER BY CASE WHEN r.Status IN (2, 6) THEN 0 ELSE 1 END, r.FromDateLocal DESC, r.RowNo DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", new
        {
            me = me.EmployeeId, status = f.Status, from = f.From?.Date, to = f.To?.Date, departmentId = f.DepartmentId, employeeId = f.EmployeeId,
            search = string.IsNullOrWhiteSpace(f.Search) ? null : "%" + f.Search.Trim() + "%", f.Offset, f.PageSize
        }, cancellationToken: ct));
        return PagedList<LeaveListRow>.From(rows, f, r => r.Total);
    }

    /// <summary>
    /// Attachment download. Same visibility as LeaveService.DetailsAsync: owner, or leave.admin / leave.view.team /
    /// leave.approve.team for an employee in scope; restricted (medical) files only for the owner and leave.admin. Every access is
    /// audited (AppAuditEvent + AppDataAccessLog); refusals answer 404 and are audited as Denied.
    /// </summary>
    public async Task<LeaveAttachmentFile?> AttachmentAsync(Guid attachmentId, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        var a = await cn.QuerySingleOrDefaultAsync<(Guid LeaveRequestID, int EmployeeID, string StoragePath, string Sha256, string ContentType, bool Restricted)>(
            new CommandDefinition(@"
SELECT a.LeaveRequestID, r.EmployeeID, a.StoragePath, a.Sha256, a.ContentType, a.Restricted
FROM dbo.AppLeaveAttachment AS a JOIN dbo.AppLeaveRequest AS r ON r.LeaveRequestID = a.LeaveRequestID
WHERE a.LeaveAttachmentID = @attachmentId AND a.DeletedUtc IS NULL", new { attachmentId }, cancellationToken: ct));
        if (a == default) return null;
        var own = a.EmployeeID == caller.EmployeeId;
        var allowed = own || (caller.HasAny(Permissions.LeaveAdmin, Permissions.LeaveViewTeam, Permissions.LeaveApproveTeam)
                              && await ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, a.EmployeeID, ct));
        if (allowed && a.Restricted && !own && !caller.Has(Permissions.LeaveAdmin)) allowed = false;
        var entry = AuditEventEntry.For(caller, AuditModules.Leave, "LeaveAttachmentViewed", "LeaveAttachment", attachmentId.ToString(),
            a.Restricted ? AuditEventCategory.Security : AuditEventCategory.Business,
            allowed ? AuditEventResult.Success : AuditEventResult.Denied, a.Restricted || !allowed ? AuditEventSeverity.Warning : AuditEventSeverity.Info) with
        {
            Metadata = new { leaveRequestId = a.LeaveRequestID, employeeId = a.EmployeeID, restricted = a.Restricted, channel = "portal" }
        };
        if (!allowed)
        {
            await events.WriteAsync(entry, cn, null, ct);
            return null;
        }
        if (!storage.Exists(a.StoragePath)) return null;
        byte[] bytes;
        await using (var s = storage.OpenRead(a.StoragePath))
        using (var ms = new MemoryStream())
        {
            await s.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
        }
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), a.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            await events.WriteAsync(entry with { Result = AuditEventResult.Failure, Metadata = new { leaveRequestId = a.LeaveRequestID, integrity = "sha256 mismatch" } }, cn, null, ct);
            throw new ReviewException("The attachment failed its integrity check (SHA-256) and is not shown.");
        }
        await events.WriteAsync(entry, cn, null, ct);
        await accessLog.LogAsync("LeaveAttachment", a.EmployeeID, "AppLeaveAttachment", attachmentId.ToString(), a.Restricted ? "restricted" : null, ct);
        var ext = a.ContentType switch { "image/png" => ".png", "image/jpeg" => ".jpg", _ => ".pdf" };
        return new LeaveAttachmentFile(new MemoryStream(bytes, writable: false), a.ContentType, $"leave-attachment-{attachmentId:N}{ext}");
    }

    // ------------------------------------------------------------------ masters: types / purposes / policies
    public async Task<IReadOnlyList<LeaveTypeForm>> TypesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<LeaveTypeForm>(new CommandDefinition(
            "SELECT LeaveTypeID, LeaveTypeCode, LeaveTypeName, LeaveTypeNameHindi, TracksBalance, SortOrder, IsActive FROM dbo.AppLeaveTypeMaster ORDER BY SortOrder, LeaveTypeName",
            cancellationToken: ct))).ToList();
    }

    public async Task SaveTypeAsync(LeaveTypeForm f, CancellationToken ct)
    {
        var p = new { f.LeaveTypeID, Code = f.LeaveTypeCode.Trim().ToUpperInvariant(), Name = f.LeaveTypeName.Trim(), Hindi = Blank(f.LeaveTypeNameHindi), f.TracksBalance, f.SortOrder, f.IsActive };
        await SaveMasterAsync(async (cn, tx) =>
        {
            if (f.LeaveTypeID is null)
            {
                var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppLeaveTypeMaster (LeaveTypeCode, LeaveTypeName, LeaveTypeNameHindi, TracksBalance, SortOrder, IsActive) VALUES (@Code, @Name, @Hindi, @TracksBalance, @SortOrder, @IsActive);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "LeaveTypeCreated", "AppLeaveTypeMaster", id, null, p, ct);
                return;
            }
            var old = await cn.QuerySingleOrDefaultAsync<LeaveTypeForm>(new CommandDefinition(
                "SELECT LeaveTypeID, LeaveTypeCode, LeaveTypeName, LeaveTypeNameHindi, TracksBalance, SortOrder, IsActive FROM dbo.AppLeaveTypeMaster WITH (UPDLOCK) WHERE LeaveTypeID = @LeaveTypeID",
                p, tx, cancellationToken: ct)) ?? throw new ReviewException("Leave type not found.");
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppLeaveTypeMaster SET LeaveTypeCode = @Code, LeaveTypeName = @Name, LeaveTypeNameHindi = @Hindi, TracksBalance = @TracksBalance, SortOrder = @SortOrder,
       IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME() WHERE LeaveTypeID = @LeaveTypeID", p, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeaveTypeUpdated", "AppLeaveTypeMaster", f.LeaveTypeID, old, p, ct);
        }, "This leave type code already exists.", ct);
    }

    public async Task<IReadOnlyList<LeavePurposeForm>> PurposesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<LeavePurposeForm>(new CommandDefinition(@"
SELECT PurposeID, PurposeCode, PurposeName, NameHindi, DefaultLeaveTypeID, RequiresEligibility, AllowsAttachment, AttachmentRestricted, ShowMarriageFor, SortOrder, IsActive
FROM dbo.AppLeavePurposeMaster ORDER BY SortOrder, PurposeName", cancellationToken: ct))).ToList();
    }

    public async Task SavePurposeAsync(LeavePurposeForm f, CancellationToken ct)
    {
        if (f.AttachmentRestricted && !f.AllowsAttachment) throw new ReviewException("A restricted (medical) attachment flag requires 'allows attachment'.");
        var p = new
        {
            f.PurposeID, Code = f.PurposeCode.Trim().ToUpperInvariant(), Name = f.PurposeName.Trim(), Hindi = Blank(f.NameHindi), f.DefaultLeaveTypeID, f.RequiresEligibility,
            f.AllowsAttachment, f.AttachmentRestricted, f.ShowMarriageFor, f.SortOrder, f.IsActive
        };
        await SaveMasterAsync(async (cn, tx) =>
        {
            if (f.PurposeID is null)
            {
                var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppLeavePurposeMaster (PurposeCode, PurposeName, NameHindi, DefaultLeaveTypeID, RequiresEligibility, AllowsAttachment, AttachmentRestricted, ShowMarriageFor, SortOrder, IsActive)
VALUES (@Code, @Name, @Hindi, @DefaultLeaveTypeID, @RequiresEligibility, @AllowsAttachment, @AttachmentRestricted, @ShowMarriageFor, @SortOrder, @IsActive);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "LeavePurposeCreated", "AppLeavePurposeMaster", id, null, p, ct);
                return;
            }
            var old = await cn.QuerySingleOrDefaultAsync<LeavePurposeForm>(new CommandDefinition(@"
SELECT PurposeID, PurposeCode, PurposeName, NameHindi, DefaultLeaveTypeID, RequiresEligibility, AllowsAttachment, AttachmentRestricted, ShowMarriageFor, SortOrder, IsActive
FROM dbo.AppLeavePurposeMaster WITH (UPDLOCK) WHERE PurposeID = @PurposeID", p, tx, cancellationToken: ct)) ?? throw new ReviewException("Purpose not found.");
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppLeavePurposeMaster SET PurposeCode = @Code, PurposeName = @Name, NameHindi = @Hindi, DefaultLeaveTypeID = @DefaultLeaveTypeID,
       RequiresEligibility = @RequiresEligibility, AllowsAttachment = @AllowsAttachment, AttachmentRestricted = @AttachmentRestricted, ShowMarriageFor = @ShowMarriageFor,
       SortOrder = @SortOrder, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME() WHERE PurposeID = @PurposeID", p, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeavePurposeUpdated", "AppLeavePurposeMaster", f.PurposeID, old, p, ct);
        }, "This purpose code already exists.", ct);
    }

    public async Task<IReadOnlyList<LeavePolicyForm>> PoliciesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<LeavePolicyForm>(new CommandDefinition(@"
SELECT t.LeaveTypeID, t.LeaveTypeName, p.MaxDaysPerRequest, p.MinAdvanceDays, ISNULL(p.AllowBackdated, 0) AS AllowBackdated, p.BackdatedMaxDays,
       p.RequiresAttachmentAfterDays, ISNULL(p.AllowNegativeBalance, 0) AS AllowNegativeBalance, CAST(CASE WHEN p.LeaveTypeID IS NULL THEN 0 ELSE 1 END AS BIT) AS [Exists]
FROM dbo.AppLeaveTypeMaster AS t LEFT JOIN dbo.AppLeavePolicy AS p ON p.LeaveTypeID = t.LeaveTypeID
ORDER BY t.SortOrder, t.LeaveTypeName", cancellationToken: ct))).ToList();
    }

    public async Task SavePolicyAsync(LeavePolicyForm f, CancellationToken ct)
    {
        var p = new { f.LeaveTypeID, f.MaxDaysPerRequest, f.MinAdvanceDays, f.AllowBackdated, f.BackdatedMaxDays, f.RequiresAttachmentAfterDays, f.AllowNegativeBalance, me = me.EmployeeId };
        await SaveMasterAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<LeavePolicyForm>(new CommandDefinition(@"
SELECT LeaveTypeID, MaxDaysPerRequest, MinAdvanceDays, AllowBackdated, BackdatedMaxDays, RequiresAttachmentAfterDays, AllowNegativeBalance
FROM dbo.AppLeavePolicy WITH (UPDLOCK, HOLDLOCK) WHERE LeaveTypeID = @LeaveTypeID", p, tx, cancellationToken: ct));
            if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeID = @LeaveTypeID", p, tx, cancellationToken: ct)) == 0)
                throw new ReviewException("Leave type not found.");
            await cn.ExecuteAsync(new CommandDefinition(old is null ? @"
INSERT dbo.AppLeavePolicy (LeaveTypeID, MaxDaysPerRequest, MinAdvanceDays, AllowBackdated, BackdatedMaxDays, RequiresAttachmentAfterDays, AllowNegativeBalance, UpdatedByEmployeeID)
VALUES (@LeaveTypeID, @MaxDaysPerRequest, @MinAdvanceDays, @AllowBackdated, @BackdatedMaxDays, @RequiresAttachmentAfterDays, @AllowNegativeBalance, @me)" : @"
UPDATE dbo.AppLeavePolicy SET MaxDaysPerRequest = @MaxDaysPerRequest, MinAdvanceDays = @MinAdvanceDays, AllowBackdated = @AllowBackdated, BackdatedMaxDays = @BackdatedMaxDays,
       RequiresAttachmentAfterDays = @RequiresAttachmentAfterDays, AllowNegativeBalance = @AllowNegativeBalance, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE LeaveTypeID = @LeaveTypeID", p, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeavePolicyChanged", "AppLeavePolicy", f.LeaveTypeID, old, p, ct);
        }, "Policy could not be saved.", ct);
    }

    // ------------------------------------------------------------------ holidays
    public async Task<IReadOnlyList<HolidayForm>> HolidaysAsync(int year, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<HolidayForm>(new CommandDefinition(@"
SELECT h.HolidayID, h.HolidayDate, h.Name, h.NameHindi, h.DepartmentID, h.UnitID, h.IsActive, d.DepartmentName, u.UnitName
FROM dbo.AppHolidayCalendar AS h LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = h.DepartmentID LEFT JOIN dbo.AppUnit AS u ON u.UnitID = h.UnitID
WHERE YEAR(h.HolidayDate) = @year ORDER BY h.HolidayDate, h.IsActive DESC", new { year }, cancellationToken: ct))).ToList();
    }

    public async Task SaveHolidayAsync(HolidayForm f, CancellationToken ct)
    {
        if (f.HolidayDate is null) throw new ReviewException("Date is required.");
        if (f.DepartmentID is not null && f.UnitID is not null) throw new ReviewException("A holiday applies to everyone, to one department or to one unit — not both.");
        var p = new { f.HolidayID, Date = f.HolidayDate.Value.Date, Name = f.Name.Trim(), Hindi = Blank(f.NameHindi), f.DepartmentID, f.UnitID, f.IsActive, me = me.EmployeeId };
        await SaveMasterAsync(async (cn, tx) =>
        {
            if (f.HolidayID is null)
            {
                var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppHolidayCalendar (HolidayDate, Name, NameHindi, DepartmentID, UnitID, IsActive, CreatedByEmployeeID) VALUES (@Date, @Name, @Hindi, @DepartmentID, @UnitID, @IsActive, @me);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "HolidayCreated", "AppHolidayCalendar", id, null, p, ct);
                return;
            }
            var old = await cn.QuerySingleOrDefaultAsync<HolidayForm>(new CommandDefinition(
                "SELECT HolidayID, HolidayDate, Name, NameHindi, DepartmentID, UnitID, IsActive FROM dbo.AppHolidayCalendar WITH (UPDLOCK) WHERE HolidayID = @HolidayID",
                p, tx, cancellationToken: ct)) ?? throw new ReviewException("Holiday not found.");
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppHolidayCalendar SET HolidayDate = @Date, Name = @Name, NameHindi = @Hindi, DepartmentID = @DepartmentID, UnitID = @UnitID, IsActive = @IsActive
WHERE HolidayID = @HolidayID", p, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "HolidayUpdated", "AppHolidayCalendar", f.HolidayID, old, p, ct);
        }, "A holiday for this date and department/unit already exists.", ct);
    }

    // ------------------------------------------------------------------ eligibility
    public async Task<IReadOnlyList<EligibilityRow>> EligibilityAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<EligibilityRow>(new CommandDefinition($@"
SELECT l.EmployeeID, e.EmployeeCode, e.FullName, l.PurposeID, p.PurposeName, l.IsEligible, s.FullName AS SetBy, l.SetUtc, l.Remarks
FROM dbo.AppLeaveEligibility AS l JOIN dbo.AppEmployee AS e ON e.EmployeeID = l.EmployeeID
JOIN dbo.AppLeavePurposeMaster AS p ON p.PurposeID = l.PurposeID LEFT JOIN dbo.AppEmployee AS s ON s.EmployeeID = l.SetByEmployeeID
WHERE {ScopeSql.Accessible("l.EmployeeID", "me")}
ORDER BY p.PurposeName, e.FullName", new { me = me.EmployeeId }, cancellationToken: ct))).ToList();
    }

    public async Task SetEligibilityAsync(int employeeId, int purposeId, bool eligible, string? remarks, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) throw new ReviewException("This employee is outside your data scope.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppLeavePurposeMaster WHERE PurposeID = @purposeId", new { purposeId }, tx, cancellationToken: ct)) == 0)
                throw new ReviewException("Purpose not found.");
            var old = await cn.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition(
                "SELECT IsEligible FROM dbo.AppLeaveEligibility WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @employeeId AND PurposeID = @purposeId", new { employeeId, purposeId }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition(old is null ? @"
INSERT dbo.AppLeaveEligibility (EmployeeID, PurposeID, IsEligible, SetByEmployeeID, Remarks) VALUES (@employeeId, @purposeId, @eligible, @me, @remarks)" : @"
UPDATE dbo.AppLeaveEligibility SET IsEligible = @eligible, SetByEmployeeID = @me, SetUtc = SYSUTCDATETIME(), Remarks = @remarks WHERE EmployeeID = @employeeId AND PurposeID = @purposeId",
                new { employeeId, purposeId, eligible, me = me.EmployeeId, remarks = Blank(remarks) }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeaveEligibilitySet", "AppLeaveEligibility", $"{employeeId}:{purposeId}", new { IsEligible = old }, new { IsEligible = eligible, Remarks = remarks }, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ approval hierarchy
    public async Task<IReadOnlyList<HierarchyRow>> HierarchyAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<HierarchyRow>(new CommandDefinition(@"
SELECT h.LeaveApprovalHierarchyID, h.EmployeeID, e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName, h.DepartmentID, d.DepartmentName, h.Level,
       h.ApproverEmployeeID, a.FullName + N' (' + a.EmployeeCode + N')' AS ApproverName, a.IsActive AS ApproverActive, h.CreatedUtc
FROM dbo.AppLeaveApprovalHierarchy AS h JOIN dbo.AppEmployee AS a ON a.EmployeeID = h.ApproverEmployeeID
LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = h.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = h.DepartmentID
WHERE h.IsActive = 1
ORDER BY CASE WHEN h.EmployeeID IS NOT NULL THEN 1 WHEN h.DepartmentID IS NOT NULL THEN 2 ELSE 3 END, d.DepartmentName, e.FullName, h.Level", cancellationToken: ct))).ToList();
    }

    /// <summary>Explicit approver for an employee, a department or the organisation default (target "E", "D", "O") at a level 1–3.
    /// Replaces the active entry for the same target and level.</summary>
    public async Task SetApproverAsync(string target, int? employeeId, int? departmentId, byte level, int approverId, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (level is < 1 or > 3) throw new ReviewException("Level must be 1, 2 or 3.");
        if (target == "E") { if (employeeId is null) throw new ReviewException("Choose the employee."); departmentId = null; }
        else if (target == "D") { if (departmentId is null) throw new ReviewException("Choose the department."); employeeId = null; }
        else { employeeId = null; departmentId = null; }
        if (employeeId == approverId) throw new ReviewException("An employee cannot approve their own leave.");
        if (employeeId is not null && !await scopes.CanAccessEmployeeAsync(employeeId.Value, ct)) throw new ReviewException("This employee is outside your data scope.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppEmployee WHERE EmployeeID = @approverId AND IsActive = 1", new { approverId }, tx, cancellationToken: ct)) == 0)
                throw new ReviewException("The approver must be an active employee.");
            var old = await cn.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(@"
SELECT ApproverEmployeeID FROM dbo.AppLeaveApprovalHierarchy WITH (UPDLOCK, HOLDLOCK)
WHERE IsActive = 1 AND Level = @level AND ((@employeeId IS NOT NULL AND EmployeeID = @employeeId) OR (@departmentId IS NOT NULL AND DepartmentID = @departmentId)
      OR (@employeeId IS NULL AND @departmentId IS NULL AND EmployeeID IS NULL AND DepartmentID IS NULL))", new { level, employeeId, departmentId }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppLeaveApprovalHierarchy SET IsActive = 0, UpdatedUtc = SYSUTCDATETIME()
WHERE IsActive = 1 AND Level = @level AND ((@employeeId IS NOT NULL AND EmployeeID = @employeeId) OR (@departmentId IS NOT NULL AND DepartmentID = @departmentId)
      OR (@employeeId IS NULL AND @departmentId IS NULL AND EmployeeID IS NULL AND DepartmentID IS NULL));
INSERT dbo.AppLeaveApprovalHierarchy (EmployeeID, DepartmentID, Level, ApproverEmployeeID, IsActive, CreatedByEmployeeID) VALUES (@employeeId, @departmentId, @level, @approverId, 1, @me);",
                new { level, employeeId, departmentId, approverId, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeaveApproverSet", "AppLeaveApprovalHierarchy", $"{target}:{employeeId ?? departmentId}:{level}",
                new { ApproverEmployeeID = old }, new { ApproverEmployeeID = approverId, Target = target, EmployeeID = employeeId, DepartmentID = departmentId, Level = level, Reason = reason }, ct);
        }, ct);
    }

    public async Task RemoveApproverAsync(int id, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var n = await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppLeaveApprovalHierarchy SET IsActive = 0, UpdatedUtc = SYSUTCDATETIME() WHERE LeaveApprovalHierarchyID = @id AND IsActive = 1", new { id }, tx, cancellationToken: ct));
            if (n == 0) throw new ReviewException("Entry not found.");
            await audit.WriteAsync(cn, tx, "LeaveApproverRemoved", "AppLeaveApprovalHierarchy", id, new { IsActive = true }, new { IsActive = false, Reason = reason }, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ balances
    public async Task<PagedList<BalanceRow>> BalancesAsync(int year, int? departmentId, int? employeeId, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<BalanceRow>(new CommandDefinition($@"
SELECT b.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, b.LeaveTypeID, t.LeaveTypeCode, b.PeriodYear, b.OpeningDays, b.Source, b.UpdatedUtc,
       ISNULL((SELECT SUM(l.Days) FROM dbo.AppLeaveBalanceLedger AS l WHERE l.EmployeeID = b.EmployeeID AND l.LeaveTypeID = b.LeaveTypeID AND l.PeriodYear = b.PeriodYear AND l.EntryType = 'Adjustment'), 0) AS Adjustments,
       ISNULL((SELECT -SUM(l.Days) FROM dbo.AppLeaveBalanceLedger AS l WHERE l.EmployeeID = b.EmployeeID AND l.LeaveTypeID = b.LeaveTypeID AND l.PeriodYear = b.PeriodYear AND l.EntryType IN ('Debit', 'Reversal')), 0) AS Used,
       b.OpeningDays + ISNULL((SELECT SUM(l.Days) FROM dbo.AppLeaveBalanceLedger AS l WHERE l.EmployeeID = b.EmployeeID AND l.LeaveTypeID = b.LeaveTypeID AND l.PeriodYear = b.PeriodYear), 0) AS Available,
       COUNT(*) OVER () AS Total
FROM dbo.AppLeaveBalance AS b JOIN dbo.AppEmployee AS e ON e.EmployeeID = b.EmployeeID
JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeID = b.LeaveTypeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE b.PeriodYear = @year AND {ScopeSql.Accessible("b.EmployeeID", "me")}
  AND (@departmentId IS NULL OR e.DepartmentID = @departmentId) AND (@employeeId IS NULL OR b.EmployeeID = @employeeId)
ORDER BY e.FullName, t.SortOrder OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { year = (short)year, me = me.EmployeeId, departmentId, employeeId, q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<BalanceRow>.From(rows, q, r => r.Total);
    }

    public async Task<IReadOnlyList<LedgerRow>> LedgerAsync(int employeeId, int year, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) throw new ReviewException("This employee is outside your data scope.");
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<LedgerRow>(new CommandDefinition(@"
SELECT TOP (500) l.EntryID, t.LeaveTypeCode, l.PeriodYear, l.Days, l.EntryType, l.LeaveRequestID, l.Reason, c.FullName AS CreatedBy, l.CreatedUtc
FROM dbo.AppLeaveBalanceLedger AS l JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeID = l.LeaveTypeID LEFT JOIN dbo.AppEmployee AS c ON c.EmployeeID = l.CreatedByEmployeeID
WHERE l.EmployeeID = @employeeId AND l.PeriodYear = @year ORDER BY l.EntryID DESC", new { employeeId, year = (short)year }, cancellationToken: ct))).ToList();
    }

    /// <summary>Sets the opening balance of one employee / type / year (Source HR) and records an 'Opening' ledger row (Days 0, old → new).</summary>
    public async Task<bool> SetOpeningAsync(int employeeId, int leaveTypeId, int year, decimal days, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (year is < 2000 or > 2100) throw new ReviewException("Invalid year.");
        if (days is < 0 or > 999) throw new ReviewException("Opening days must be between 0 and 999.");
        days = Math.Round(days, 2);
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) throw new ReviewException("This employee is outside your data scope.");
        return await db.InTransactionAsync(async (cn, tx) =>
        {
            var type = await cn.QuerySingleOrDefaultAsync<(string Code, bool TracksBalance)>(new CommandDefinition(
                "SELECT LeaveTypeCode, TracksBalance FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeID = @leaveTypeId", new { leaveTypeId }, tx, cancellationToken: ct));
            if (type == default) throw new ReviewException("Leave type not found.");
            if (!type.TracksBalance) throw new ReviewException($"Leave type {type.Code} does not track a balance.");
            if (await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }, tx, cancellationToken: ct)) == 0)
                throw new ReviewException("Employee not found.");
            var old = await cn.QuerySingleOrDefaultAsync<decimal?>(new CommandDefinition(
                "SELECT OpeningDays FROM dbo.AppLeaveBalance WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @employeeId AND LeaveTypeID = @leaveTypeId AND PeriodYear = @year",
                new { employeeId, leaveTypeId, year = (short)year }, tx, cancellationToken: ct));
            if (old == days) return false;
            await cn.ExecuteAsync(new CommandDefinition(old is null ? @"
INSERT dbo.AppLeaveBalance (EmployeeID, LeaveTypeID, PeriodYear, OpeningDays, Source, UpdatedByEmployeeID) VALUES (@employeeId, @leaveTypeId, @year, @days, 'HR', @me)" : @"
UPDATE dbo.AppLeaveBalance SET OpeningDays = @days, Source = 'HR', UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE EmployeeID = @employeeId AND LeaveTypeID = @leaveTypeId AND PeriodYear = @year", new { employeeId, leaveTypeId, year = (short)year, days, me = me.EmployeeId }, tx, cancellationToken: ct));
            var text = Truncate($"Opening balance {(old is null ? "set to" : "changed from " + old.Value.ToString("0.##", CultureInfo.InvariantCulture) + " to")} {days.ToString("0.##", CultureInfo.InvariantCulture)}: {reason}", 500);
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID, Reason, CreatedByEmployeeID)
VALUES (@employeeId, @leaveTypeId, @year, 0, 'Opening', NULL, @text, @me)", new { employeeId, leaveTypeId, year = (short)year, text, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeaveOpeningBalanceSet", "AppLeaveBalance", $"{employeeId}:{type.Code}:{year}", new { OpeningDays = old }, new { OpeningDays = days, Reason = reason }, ct);
            return true;
        }, ct);
    }

    /// <summary>± days on an existing balance (ledger 'Adjustment'). Refused when no balance is maintained (never invented).</summary>
    public async Task AdjustAsync(int employeeId, int leaveTypeId, int year, decimal days, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (days == 0 || Math.Abs(days) > 365) throw new ReviewException("Adjustment must be non-zero and at most 365 days.");
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) throw new ReviewException("This employee is outside your data scope.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var exists = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppLeaveBalance WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @employeeId AND LeaveTypeID = @leaveTypeId AND PeriodYear = @year",
                new { employeeId, leaveTypeId, year = (short)year }, tx, cancellationToken: ct));
            if (exists == 0) throw new ReviewException("No balance is maintained for this employee, type and year — set the opening balance first.");
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID, Reason, CreatedByEmployeeID)
VALUES (@employeeId, @leaveTypeId, @year, @days, 'Adjustment', NULL, @reason, @me)", new { employeeId, leaveTypeId, year = (short)year, days = Math.Round(days, 2), reason = Truncate(reason, 500), me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "LeaveBalanceAdjusted", "AppLeaveBalance", $"{employeeId}:{leaveTypeId}:{year}", null, new { Days = days, Reason = reason }, ct);
        }, ct);
    }

    /// <summary>
    /// CSV import of opening balances: <c>EmployeeCode,LeaveTypeCode,Year,OpeningDays[,Reason]</c> (header optional). Each line is
    /// applied on its own (outcome per line); lines with unknown codes, employees outside the scope or invalid numbers are refused.
    /// </summary>
    public async Task<IReadOnlyList<BalanceImportLine>> ImportBalancesAsync(Stream csv, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        var results = new List<BalanceImportLine>();
        using var reader = new StreamReader(csv, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        Dictionary<string, (int Id, bool Tracks)> types;
        using (var cn = await db.OpenAsync(ct))
            types = (await cn.QueryAsync<(int Id, string Code, bool Tracks)>(new CommandDefinition("SELECT LeaveTypeID, LeaveTypeCode, TracksBalance FROM dbo.AppLeaveTypeMaster", cancellationToken: ct)))
                .ToDictionary(t => t.Code.Trim().ToUpperInvariant(), t => (t.Id, t.Tracks));
        var lineNo = 0;
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            lineNo++;
            if (lineNo > 5001) { results.Add(new(lineNo, "", "Error", "At most 5000 lines per import; the rest was not read.")); break; }
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = line.Split(new[] { ',', ';', '\t' }).Select(c => c.Trim().Trim('"')).ToArray();
            if (lineNo == 1 && cells[0].Equals("EmployeeCode", StringComparison.OrdinalIgnoreCase)) continue;
            string Fail(string why) { results.Add(new(lineNo, Truncate(line, 120)!, "Error", why)); return why; }
            if (cells.Length < 4) { Fail("Expected EmployeeCode,LeaveTypeCode,Year,OpeningDays[,Reason]."); continue; }
            if (!types.TryGetValue(cells[1].ToUpperInvariant(), out var type)) { Fail("Unknown leave type code."); continue; }
            if (!type.Tracks) { Fail("This leave type does not track a balance."); continue; }
            if (!int.TryParse(cells[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) || year is < 2000 or > 2100) { Fail("Invalid year."); continue; }
            if (!decimal.TryParse(cells[3], NumberStyles.Number, CultureInfo.InvariantCulture, out var days)) { Fail("Invalid number of days (use '.' as decimal separator)."); continue; }
            int? employeeId;
            using (var cn = await db.OpenAsync(ct))
                employeeId = await cn.QuerySingleOrDefaultAsync<int?>(new CommandDefinition("SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = @code", new { code = cells[0] }, cancellationToken: ct));
            if (employeeId is null) { Fail("Unknown employee code."); continue; }
            try
            {
                var lineReason = cells.Length > 4 && cells[4].Length >= 3 ? $"{reason} — {cells[4]}" : reason;
                var changed = await SetOpeningAsync(employeeId.Value, type.Id, year, days, "CSV import: " + lineReason, ct);
                results.Add(new(lineNo, Truncate(line, 120)!, changed ? "Imported" : "Unchanged", null));
            }
            catch (ReviewException ex) { Fail(ex.Message); }
        }
        await audit.WriteAsync("LeaveBalancesImported", "AppLeaveBalance", null, null,
            new { Lines = results.Count, Imported = results.Count(r => r.Outcome == "Imported"), Errors = results.Count(r => r.Outcome == "Error"), Reason = reason }, ct);
        return results;
    }

    // ------------------------------------------------------------------ helpers
    private async Task SaveMasterAsync(Func<IDbConnection, IDbTransaction, Task> work, string duplicateMessage, CancellationToken ct)
    {
        try { await db.InTransactionAsync(work, ct); }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException(duplicateMessage); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547) { throw new ReviewException("The values violate a rule of the database (check limits / references)."); }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
