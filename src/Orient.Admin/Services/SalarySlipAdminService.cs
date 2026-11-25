using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Common;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.SalarySlips;

namespace Orient.Admin.Services;

public sealed class SlipMappingRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public bool IsActive { get; set; }
    public string? CardNumber { get; set; }
    /// <summary>Only whether a DOB is recorded — the value is never shown in lists.</summary>
    public bool HasDateOfBirth { get; set; }
    public bool HasDateOfJoining { get; set; }
    public int Total { get; set; }
}

public sealed class SlipRow
{
    public int SalarySlipID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public short SalaryYear { get; set; }
    public byte SalaryMonth { get; set; }
    public byte FileStatus { get; set; }
    public int Versions { get; set; }
    public long? SizeBytes { get; set; }
    public string? FileSha256 { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? VersionUtc { get; set; }
    public string? UploadedBy { get; set; }
    public int Total { get; set; }
}

public sealed class ImportBatchRow
{
    public int BatchID { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string? ByName { get; set; }
    public string? SourceDescription { get; set; }
    public int Total { get; set; }
    public int Imported { get; set; }
    public int Duplicates { get; set; }
    public int Invalid { get; set; }
    public int Unmapped { get; set; }
    public int Replaced { get; set; }
}

public sealed class ImportItemRow
{
    public long ItemID { get; set; }
    public string FileName { get; set; } = "";
    public string Outcome { get; set; } = "";
    public int? EmployeeID { get; set; }
    public string? EmployeeName { get; set; }
    public int? SalarySlipID { get; set; }
    public string? Details { get; set; }
}

public sealed class VerificationAuditRow
{
    public long VerificationAuditID { get; set; }
    public DateTime AttemptUtc { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public Guid? DeviceID { get; set; }
    public string Result { get; set; } = "";
    public string? FailureReason { get; set; }
    public string? IpAddress { get; set; }
    public int Total { get; set; }
}

public sealed class SlipAccessAuditRow
{
    public long AccessAuditID { get; set; }
    public DateTime AtUtc { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? SalarySlipID { get; set; }
    public int? RequestedSlipID { get; set; }
    public string Action { get; set; } = "";
    public string Result { get; set; } = "";
    public Guid? DeviceID { get; set; }
    public string? IpAddress { get; set; }
    public int Total { get; set; }
}

public sealed record SlipFile(byte[] Content, string FileName);

/// <summary>
/// Portal side of salary slips (design §5): card number / DOB mapping (salaryslip.admin; audited WITHOUT the values), slip lists
/// (never the PDF content), admin view/download of a slip (salaryslip.admin, scope, SHA-256 check, audited in
/// AppSalarySlipAccessAudit + AppAuditEvent), import batch reports and the verification / access audit views. Import itself and the
/// missing-slips report run in the shared SalarySlipImportService.
/// </summary>
public sealed partial class SalarySlipAdminService(Db db, PortalAudit audit, ICurrentUser me, IScopeResolver scopes, SalarySlipFileStore files,
    IAuditEventWriter events, PortalActor actor)
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9\-]{0,29}$", RegexOptions.CultureInvariant)]
    private static partial Regex CardPattern();

    public async Task<PagedList<SlipMappingRow>> MappingAsync(string? search, int? departmentId, bool unmappedOnly, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SlipMappingRow>(new CommandDefinition($@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, e.IsActive, e.CardNumber,
       CAST(CASE WHEN e.DateOfBirthLocal IS NULL THEN 0 ELSE 1 END AS BIT) AS HasDateOfBirth,
       CAST(CASE WHEN e.DateOfJoiningLocal IS NULL THEN 0 ELSE 1 END AS BIT) AS HasDateOfJoining,
       COUNT(*) OVER () AS Total
FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE {ScopeSql.Accessible("e.EmployeeID", "me")}
  AND (@search IS NULL OR e.FullName LIKE @search OR e.EmployeeCode LIKE @search OR e.CardNumber LIKE @search)
  AND (@departmentId IS NULL OR e.DepartmentID = @departmentId)
  AND (@unmapped = 0 OR e.CardNumber IS NULL OR e.DateOfBirthLocal IS NULL OR e.DateOfJoiningLocal IS NULL)
ORDER BY e.IsActive DESC, e.FullName OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", new
        {
            me = me.EmployeeId, search = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%", departmentId, unmapped = unmappedOnly, q.Offset, q.PageSize
        }, cancellationToken: ct));
        return PagedList<SlipMappingRow>.From(rows, q, r => r.Total);
    }

    /// <summary>
    /// Sets / clears the card number and / or the date of birth (HR data used for the employee's salary-slip verification).
    /// The audit records only WHAT changed, never the values (design §2 "never stored").
    /// </summary>
    public async Task SetMappingAsync(int employeeId, string? cardNumber, bool changeCard, DateTime? dateOfBirth, bool changeDob, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (!changeCard && !changeDob) throw new ReviewException("Nothing to change.");
        var card = string.IsNullOrWhiteSpace(cardNumber) ? null : cardNumber.Trim().ToUpperInvariant();
        if (changeCard && card is not null && !CardPattern().IsMatch(card))
            throw new ReviewException("Card number: 1–30 letters, digits or '-' (it must match the salary-slip file names <CardNumber>_<YYYY>-<MM>.pdf).");
        if (changeDob && dateOfBirth is { } dob && (dob.Date > DateTime.Today.AddYears(-14) || dob.Year < 1900))
            throw new ReviewException("The date of birth is not plausible.");
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) throw new ReviewException("This employee is outside your data scope.");
        try
        {
            await db.InTransactionAsync(async (cn, tx) =>
            {
                var old = await cn.QuerySingleOrDefaultAsync<(string? CardNumber, DateTime? Dob)>(new CommandDefinition(
                    "SELECT CardNumber, DateOfBirthLocal FROM dbo.AppEmployee WITH (UPDLOCK) WHERE EmployeeID = @employeeId", new { employeeId }, tx, cancellationToken: ct));
                var cardChanged = changeCard && !string.Equals(old.CardNumber, card, StringComparison.Ordinal);
                var dobChanged = changeDob && old.Dob?.Date != dateOfBirth?.Date;
                if (!cardChanged && !dobChanged) return;
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppEmployee SET CardNumber = CASE WHEN @cardChanged = 1 THEN @card ELSE CardNumber END,
       DateOfBirthLocal = CASE WHEN @dobChanged = 1 THEN @dob ELSE DateOfBirthLocal END,
       UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE EmployeeID = @employeeId", new { cardChanged, card, dobChanged, dob = dateOfBirth?.Date, me = me.EmployeeId, employeeId }, tx, cancellationToken: ct));
                // values are deliberately NOT audited
                await audit.WriteAsync(cn, tx, "SalarySlipIdentityChanged", "AppEmployee", employeeId,
                    new { HadCardNumber = old.CardNumber is not null, HadDateOfBirth = old.Dob is not null },
                    new { CardNumberChanged = cardChanged, CardNumberCleared = cardChanged && card is null, DateOfBirthChanged = dobChanged,
                          DateOfBirthCleared = dobChanged && dateOfBirth is null, Reason = reason }, ct);
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("This card number is already assigned to another employee."); }
    }

    public async Task<IReadOnlyList<ImportBatchRow>> BatchesAsync(int take, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<ImportBatchRow>(new CommandDefinition(@"
SELECT TOP (@take) b.BatchID, b.StartedUtc, b.FinishedUtc, e.FullName AS ByName, b.SourceDescription, b.Total, b.Imported, b.Duplicates, b.Invalid, b.Unmapped, b.Replaced
FROM dbo.AppSalarySlipImportBatch AS b LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = b.ByEmployeeID ORDER BY b.BatchID DESC", new { take }, cancellationToken: ct))).ToList();
    }

    public async Task<(ImportBatchRow? Batch, IReadOnlyList<ImportItemRow> Items)> BatchAsync(int batchId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var batch = await cn.QuerySingleOrDefaultAsync<ImportBatchRow>(new CommandDefinition(@"
SELECT b.BatchID, b.StartedUtc, b.FinishedUtc, e.FullName AS ByName, b.SourceDescription, b.Total, b.Imported, b.Duplicates, b.Invalid, b.Unmapped, b.Replaced
FROM dbo.AppSalarySlipImportBatch AS b LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = b.ByEmployeeID WHERE b.BatchID = @batchId", new { batchId }, cancellationToken: ct));
        var items = (await cn.QueryAsync<ImportItemRow>(new CommandDefinition(@"
SELECT i.ItemID, i.FileName, i.Outcome, i.EmployeeID, e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName, i.SalarySlipID, i.Details
FROM dbo.AppSalarySlipImportItem AS i LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = i.EmployeeID WHERE i.BatchID = @batchId ORDER BY i.ItemID",
            new { batchId }, cancellationToken: ct))).ToList();
        return (batch, items);
    }

    public async Task<PagedList<SlipRow>> SlipsAsync(int? employeeId, int? year, int? month, byte? status, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SlipRow>(new CommandDefinition($@"
SELECT s.SalarySlipID, s.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, s.SalaryYear, s.SalaryMonth, s.FileStatus,
       (SELECT COUNT(*) FROM dbo.AppSalarySlipFileVersion AS v2 WHERE v2.SalarySlipID = s.SalarySlipID) AS Versions,
       v.SizeBytes, v.FileSha256, s.CreatedUtc, v.CreatedUtc AS VersionUtc, u.FullName AS UploadedBy, COUNT(*) OVER () AS Total
FROM dbo.AppSalarySlip AS s JOIN dbo.AppEmployee AS e ON e.EmployeeID = s.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppSalarySlipFileVersion AS v ON v.VersionID = s.CurrentVersionID
LEFT JOIN dbo.AppEmployee AS u ON u.EmployeeID = v.CreatedByEmployeeID
WHERE {ScopeSql.Accessible("s.EmployeeID", "me")}
  AND (@employeeId IS NULL OR s.EmployeeID = @employeeId) AND (@year IS NULL OR s.SalaryYear = @year) AND (@month IS NULL OR s.SalaryMonth = @month)
  AND (@status IS NULL OR s.FileStatus = @status)
ORDER BY s.SalaryYear DESC, s.SalaryMonth DESC, e.FullName OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { me = me.EmployeeId, employeeId, year, month, status, q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<SlipRow>.From(rows, q, r => r.Total);
    }

    /// <summary>Admin view / download of one slip (salaryslip.admin, employee in scope, file integrity verified). Always audited.</summary>
    public async Task<SlipFile> AdminFileAsync(int slipId, bool download, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (!caller.Has(Permissions.SalarySlipAdmin)) throw new ReviewException("Permission salaryslip.admin is required.");
        using var cn = await db.OpenAsync(ct);
        var slip = await cn.QuerySingleOrDefaultAsync<(int EmployeeID, short SalaryYear, byte SalaryMonth, byte FileStatus, string? FileReference, string? FileSha256)>(
            new CommandDefinition(@"
SELECT s.EmployeeID, s.SalaryYear, s.SalaryMonth, s.FileStatus, v.FileReference, v.FileSha256
FROM dbo.AppSalarySlip AS s LEFT JOIN dbo.AppSalarySlipFileVersion AS v ON v.VersionID = s.CurrentVersionID WHERE s.SalarySlipID = @slipId", new { slipId }, cancellationToken: ct));
        var action = download ? SalarySlipAccessActions.Download : SalarySlipAccessActions.View;
        async Task AuditAsync(string result, string? note)
        {
            // Access audit row of the ADMIN (SalarySlipID is reserved for the caller's own slips; the requested id is kept).
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppSalarySlipAccessAudit (EmployeeID, SalarySlipID, RequestedSlipID, Action, Result, DeviceID, IpAddress) VALUES (@me, NULL, @slipId, @action, @result, NULL, @ip)",
                new { me = caller.EmployeeId, slipId, action, result, ip = caller.IpAddress is { Length: > 45 } ipx ? ipx[..45] : caller.IpAddress }, cancellationToken: ct));
            await events.WriteAsync(AuditEventEntry.For(caller, AuditModules.SalarySlip, download ? "AdminSlipDownloaded" : "AdminSlipViewed", "SalarySlip",
                slipId.ToString(CultureInfo.InvariantCulture), AuditEventCategory.Admin, result, AuditEventSeverity.Warning) with
            { Metadata = new { slipEmployeeId = slip == default ? (int?)null : slip.EmployeeID, note, channel = "portal" } }, cn, null, ct);
        }
        if (slip == default || !await ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, slip.EmployeeID, ct))
        {
            await AuditAsync(AuditEventResult.Denied, slip == default ? "unknown slip" : "outside scope");
            throw new ReviewException("Salary slip not found.");
        }
        var path = files.Resolve(slip.FileReference);
        byte[]? bytes = null;
        if (path is not null && File.Exists(path)) bytes = await File.ReadAllBytesAsync(path, ct);
        if (bytes is null || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), slip.FileSha256?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            await AuditAsync(AuditEventResult.Failure, bytes is null ? "file missing" : "sha256 mismatch");
            throw new ReviewException("The salary slip file is missing or damaged (SHA-256 check failed). Re-import the slip.");
        }
        await AuditAsync(AuditEventResult.Success, null);
        return new SlipFile(bytes, $"SalarySlip_{slip.SalaryYear:D4}-{slip.SalaryMonth:D2}_{slip.EmployeeID}.pdf");
    }

    public async Task<PagedList<VerificationAuditRow>> VerificationAuditAsync(int? employeeId, DateTime fromUtc, DateTime toUtc, string? result, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<VerificationAuditRow>(new CommandDefinition($@"
SELECT v.VerificationAuditID, v.AttemptUtc, e.EmployeeCode, e.FullName, v.DeviceID, v.Result, v.FailureReason, v.IpAddress, COUNT(*) OVER () AS Total
FROM dbo.AppSalarySlipVerificationAudit AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
WHERE {ScopeSql.Accessible("v.EmployeeID", "me")} AND v.AttemptUtc >= @fromUtc AND v.AttemptUtc < @toUtc
  AND (@employeeId IS NULL OR v.EmployeeID = @employeeId) AND (@result IS NULL OR v.Result = @result)
ORDER BY v.VerificationAuditID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { me = me.EmployeeId, fromUtc, toUtc, employeeId, result = string.IsNullOrWhiteSpace(result) ? null : result, q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<VerificationAuditRow>.From(rows, q, r => r.Total);
    }

    public async Task<PagedList<SlipAccessAuditRow>> AccessAuditAsync(int? employeeId, DateTime fromUtc, DateTime toUtc, string? result, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SlipAccessAuditRow>(new CommandDefinition($@"
SELECT a.AccessAuditID, a.AtUtc, e.EmployeeCode, e.FullName, a.SalarySlipID, a.RequestedSlipID, a.Action, a.Result, a.DeviceID, a.IpAddress, COUNT(*) OVER () AS Total
FROM dbo.AppSalarySlipAccessAudit AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
WHERE {ScopeSql.Accessible("a.EmployeeID", "me")} AND a.AtUtc >= @fromUtc AND a.AtUtc < @toUtc
  AND (@employeeId IS NULL OR a.EmployeeID = @employeeId) AND (@result IS NULL OR a.Result = @result)
ORDER BY a.AccessAuditID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { me = me.EmployeeId, fromUtc, toUtc, employeeId, result = string.IsNullOrWhiteSpace(result) ? null : result, q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<SlipAccessAuditRow>.From(rows, q, r => r.Total);
    }
}
