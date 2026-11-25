using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.SalarySlips;

/// <summary>Section "SalarySlipStorage". Empty RootPath ⇒ the salary-slip feature reports "unavailable" (503 FEATURE_UNAVAILABLE).</summary>
public sealed class SalarySlipStorageOptions
{
    public const string Section = "SalarySlipStorage";
    /// <summary>Absolute folder (outside any web root) holding the PDFs; AppSalarySlipFileVersion.FileReference is relative to it.</summary>
    public string RootPath { get; set; } = "";
    /// <summary>Server folder the portal may import from (salaryslip.import). Empty = folder import disabled.</summary>
    public string ImportPath { get; set; } = "";
    public long MaxFileBytes { get; set; } = 10L * 1024 * 1024;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(RootPath);
}

/// <summary>Error codes of the salary-slip endpoints (in addition to Orient.Contracts.ErrorCodes).</summary>
public static class SalarySlipErrorCodes
{
    public const string FeatureUnavailable = "FEATURE_UNAVAILABLE";
    /// <summary>403 (never 401) when the X-SalarySlip-Grant header is missing, expired, revoked or bound to another device/session.</summary>
    public const string VerificationRequired = "SALARYSLIP_GRANT_REQUIRED";
    public const string FileDamaged = "FILE_DAMAGED";
    public const string DownloadDisabled = "DOWNLOAD_DISABLED";
}

/// <summary>Canonical path resolution under the salary-slip root (no traversal, never a URL).</summary>
public sealed class SalarySlipFileStore(IOptions<SalarySlipStorageOptions> options)
{
    public bool IsConfigured => options.Value.IsConfigured;
    public long MaxFileBytes => options.Value.MaxFileBytes;
    public string ImportPath => options.Value.ImportPath;

    private string Root => Path.GetFullPath(options.Value.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Full path of a relative reference, or null when it is not a safe relative path inside the root.</summary>
    public string? Resolve(string? relative)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(relative)) return null;
        if (relative.Contains(':') || relative.Contains("..", StringComparison.Ordinal) || relative.StartsWith('/') || relative.StartsWith('\\')) return null;
        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>Writes bytes atomically under a new relative path and returns it ("yyyy/MM/{employeeId}_{guid}.pdf").</summary>
    public async Task<string> SaveAsync(int employeeId, int year, int month, byte[] bytes, CancellationToken ct)
    {
        var relative = $"{year:D4}/{month:D2}/{employeeId.ToString(CultureInfo.InvariantCulture)}_{Guid.NewGuid():N}.pdf";
        var full = Resolve(relative) ?? throw new InvalidOperationException("Salary slip storage is not configured.");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, ct);
        File.Move(temp, full, overwrite: false);
        return relative;
    }
}

public sealed record SalarySlipFile(byte[] Content, string FileName, string Sha256, bool AsAttachment);

/// <summary>
/// Salary slips for the employee (design §5): verification (card number / DOB / DOJ compared server-side, generic failure
/// message, lockout, audit WITHOUT the submitted values), 256-bit grants (only the SHA-256 is stored) bound to
/// employee + device + session, list and PDF streaming with ownership, integrity (SHA-256) and access auditing.
/// Actor: <see cref="CallerContext"/> (mobile session; a portal actor has no device/session and gets an unbound grant).
/// </summary>
public sealed class SalarySlipService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IAuditEventWriter audit,
    SalarySlipFileStore files, ILogger<SalarySlipService> logger)
{
    public const string GenericFailureMessage = "The details do not match our records.";
    /// <summary>Denied PDF requests within 24 h after which AlertType 23 (SalarySlipAccessFailure) is raised.</summary>
    public const int DeniedAlertThreshold = 3;

    private void EnsureAvailable()
    {
        if (!files.IsConfigured)
            throw new OrientApiException(503, SalarySlipErrorCodes.FeatureUnavailable, "Salary slips are not available yet. Please contact HR.");
    }

    public static string NormalizeCard(string? card) =>
        new string((card ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    public static string HashGrant(string grant) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(grant))).ToLowerInvariant();

    // ------------------------------------------------------------------ verify
    public async Task<SalarySlipVerifyResponse> VerifyAsync(CallerContext caller, SalarySlipVerifyRequest req, CancellationToken ct)
    {
        if (!caller.Has(Permissions.SalarySlipOwn)) throw OrientApiException.Forbidden("Permission salaryslip.own is required.");
        if (req is null || string.IsNullOrWhiteSpace(req.CardNumber) || req.CardNumber.Length > 60 || req.DateOfBirth == default || req.DateOfJoining == default)
            throw OrientApiException.Validation("cardNumber", "Card number, date of birth and date of joining are required.");
        var now = clock.UtcNow;
        var maxAttempts = Math.Clamp(await settings.GetIntAsync(SettingKeys.SalarySlipMaxVerificationAttempts, 5, caller.EmployeeId, ct), 1, 20);
        var lockMinutes = Math.Clamp(await settings.GetIntAsync(SettingKeys.SalarySlipLockoutMinutes, 30, caller.EmployeeId, ct), 1, 1440);
        var expiryMinutes = Math.Clamp(await settings.GetIntAsync(SettingKeys.SalarySlipVerificationExpiryMinutes, 10, caller.EmployeeId, ct), 1, 60);
        Guid? device = caller.IsMobileSession() ? caller.DeviceId : null;
        Guid? session = caller.SessionId == Guid.Empty ? null : caller.SessionId;

        return await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            // serialise attempts of one employee so the lockout count cannot be raced
            await cn.ExecuteAsync(new CommandDefinition("EXEC sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000",
                new { res = "orient:salaryverify:" + caller.EmployeeId.ToString(CultureInfo.InvariantCulture) }, tx, cancellationToken: ct));
            var window = now.AddMinutes(-lockMinutes);
            var lastSuccess = await cn.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                "SELECT MAX(AttemptUtc) FROM dbo.AppSalarySlipVerificationAudit WHERE EmployeeID = @me AND Result = 'Success'", new { me = caller.EmployeeId }, tx, cancellationToken: ct));
            var since = lastSuccess is { } ls && ls > window ? ls : window;
            var failures = (await cn.QueryAsync<DateTime>(new CommandDefinition("""
                SELECT AttemptUtc FROM dbo.AppSalarySlipVerificationAudit WHERE EmployeeID = @me AND Result = 'Failure' AND AttemptUtc > @since ORDER BY AttemptUtc DESC
                """, new { me = caller.EmployeeId, since }, tx, cancellationToken: ct))).ToList();

            async Task RecordAsync(string result, string? reason)
            {
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppSalarySlipVerificationAudit (EmployeeID, DeviceID, SessionID, AttemptUtc, Result, FailureReason, IpAddress)
                    VALUES (@me, @device, @session, @now, @result, @reason, @ip)
                    """, new
                {
                    me = caller.EmployeeId, device, session, now, result = Db.Ansi(result, 10), reason = Db.Ansi(reason, 30), ip = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45)
                }, tx, cancellationToken: ct));
                // Never the submitted values; the internal reason is only in the restricted verification audit.
                await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.SalarySlip, "Verification" + result, "SalarySlipVerification", null, AuditEventCategory.Security,
                    result == "Success" ? AuditEventResult.Success : result == "Locked" ? AuditEventResult.Denied : AuditEventResult.Failure,
                    result == "Success" ? AuditEventSeverity.Info : AuditEventSeverity.Warning), cn, tx, ct);
            }

            if (failures.Count >= maxAttempts)
            {
                var lockedUntil = Db.Utc(failures[0]).AddMinutes(lockMinutes);
                await RecordAsync("Locked", SalarySlipVerificationFailures.Locked);
                return new SalarySlipVerifyResponse { Verified = false, Message = GenericFailureMessage, LockedUntilUtc = lockedUntil };
            }

            var hr = await cn.QuerySingleAsync<(string? CardNumber, DateTime? DateOfBirthLocal, DateTime? DateOfJoiningLocal)>(new CommandDefinition(
                "SELECT CardNumber, DateOfBirthLocal, DateOfJoiningLocal FROM dbo.AppEmployee WHERE EmployeeID = @me", new { me = caller.EmployeeId }, tx, cancellationToken: ct));
            string? reason = null;
            if (hr.CardNumber is null || hr.DateOfBirthLocal is null || hr.DateOfJoiningLocal is null) reason = SalarySlipVerificationFailures.NoHrData;
            else
            {
                var cardOk = FixedEquals(NormalizeCard(hr.CardNumber), NormalizeCard(req.CardNumber));
                var dobOk = hr.DateOfBirthLocal.Value.Date == req.DateOfBirth.Date;
                var dojOk = hr.DateOfJoiningLocal.Value.Date == req.DateOfJoining.Date;
                reason = !cardOk ? SalarySlipVerificationFailures.CardMismatch : !dobOk ? SalarySlipVerificationFailures.DobMismatch
                       : !dojOk ? SalarySlipVerificationFailures.DojMismatch : null;
            }
            if (reason is not null)
            {
                await RecordAsync("Failure", reason);
                if (failures.Count + 1 >= maxAttempts)
                {
                    await OpsWriter.RaiseAlertAsync(cn, tx, AlertType.SalarySlipAccessFailure, AlertSeverity.Warning,
                        $"SalarySlipVerify:emp:{caller.EmployeeId}:{clock.TodayLocal():yyyyMMdd}", "Salary slip verification locked",
                        $"{maxAttempts} failed salary-slip verifications; verification locked for {lockMinutes} min.", caller.EmployeeId,
                        device, caller.DepartmentId, details: SecurityAlertNature.SuspectedManipulation + " (repeated failed verification; may also be mistyped details)", ct: ct);
                    return new SalarySlipVerifyResponse { Verified = false, Message = GenericFailureMessage, LockedUntilUtc = now.AddMinutes(lockMinutes) };
                }
                return new SalarySlipVerifyResponse { Verified = false, Message = GenericFailureMessage };
            }

            var grant = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var expires = now.AddMinutes(expiryMinutes);
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppSalarySlipAccessGrant SET RevokedUtc = @now
                WHERE EmployeeID = @me AND RevokedUtc IS NULL AND ExpiresUtc > @now AND ISNULL(DeviceID, '00000000-0000-0000-0000-000000000000') = ISNULL(@device, '00000000-0000-0000-0000-000000000000');
                INSERT dbo.AppSalarySlipAccessGrant (GrantID, EmployeeID, DeviceID, SessionID, TokenHash, IssuedUtc, ExpiresUtc) VALUES (NEWID(), @me, @device, @session, @hash, @now, @expires);
                """, new { me = caller.EmployeeId, device, session, hash = Db.Ansi(HashGrant(grant), 64, true), now, expires }, tx, cancellationToken: ct));
            await RecordAsync("Success", null);
            return new SalarySlipVerifyResponse { Verified = true, Grant = grant, ExpiresUtc = expires };
        }, ct);
    }

    private async Task EnsureGrantAsync(IDbConnection cn, CallerContext caller, string? grant, CancellationToken ct)
    {
        if (!await settings.GetBoolAsync(SettingKeys.SalarySlipVerificationRequired, true, caller.EmployeeId, ct)) return;
        if (string.IsNullOrWhiteSpace(grant) || grant.Length > 200) throw new OrientApiException(403, SalarySlipErrorCodes.VerificationRequired, "Please verify your details first.");
        Guid? device = caller.IsMobileSession() ? caller.DeviceId : null;
        Guid? session = caller.SessionId == Guid.Empty ? null : caller.SessionId;
        var ok = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppSalarySlipAccessGrant
            WHERE TokenHash = @hash AND EmployeeID = @me AND RevokedUtc IS NULL AND ExpiresUtc > SYSUTCDATETIME()
              AND ISNULL(DeviceID, '00000000-0000-0000-0000-000000000000') = ISNULL(@device, '00000000-0000-0000-0000-000000000000')
              AND ISNULL(SessionID, '00000000-0000-0000-0000-000000000000') = ISNULL(@session, '00000000-0000-0000-0000-000000000000')
            """, new { hash = Db.Ansi(HashGrant(grant.Trim()), 64, true), me = caller.EmployeeId, device, session }, cancellationToken: ct));
        if (ok == 0) throw new OrientApiException(403, SalarySlipErrorCodes.VerificationRequired, "Your verification has expired. Please verify your details again.");
    }

    private Task AccessAuditAsync(IDbConnection cn, CallerContext caller, int? slipId, int? requested, string action, string result, CancellationToken ct) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppSalarySlipAccessAudit (EmployeeID, SalarySlipID, RequestedSlipID, Action, Result, DeviceID, IpAddress)
            VALUES (@me, @slipId, @requested, @action, @result, @device, @ip)
            """, new
        {
            me = caller.EmployeeId, slipId, requested, action = Db.Ansi(action, 20), result = Db.Ansi(result, 10),
            device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null, ip = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45)
        }, cancellationToken: ct));

    // ------------------------------------------------------------------ list
    public async Task<SalarySlipListResponse> ListAsync(CallerContext caller, string? grant, CancellationToken ct)
    {
        if (!caller.Has(Permissions.SalarySlipOwn)) throw OrientApiException.Forbidden("Permission salaryslip.own is required.");
        EnsureAvailable();
        using var cn = await factory.OpenAsync(ct);
        await EnsureGrantAsync(cn, caller, grant, ct);
        var months = Math.Clamp(await settings.GetIntAsync(SettingKeys.SalarySlipHistoryMonths, 3, caller.EmployeeId, ct), 1, 36);
        var today = clock.TodayLocal();
        // the current month and the previous <months> months
        var minIndex = today.Year * 12 + (today.Month - 1) - months;
        var items = (await cn.QueryAsync<(int SalarySlipID, short SalaryYear, byte SalaryMonth, byte FileStatus, long? SizeBytes, DateTime? UploadedUtc)>(new CommandDefinition("""
            SELECT s.SalarySlipID, s.SalaryYear, s.SalaryMonth, s.FileStatus, v.SizeBytes, v.CreatedUtc AS UploadedUtc
            FROM dbo.AppSalarySlip AS s JOIN dbo.AppSalarySlipFileVersion AS v ON v.VersionID = s.CurrentVersionID
            WHERE s.EmployeeID = @me AND s.FileStatus = 1 AND s.SalaryYear * 12 + s.SalaryMonth - 1 >= @minIndex
            ORDER BY s.SalaryYear DESC, s.SalaryMonth DESC
            """, new { me = caller.EmployeeId, minIndex }, cancellationToken: ct)))
            .Select(x => new SalarySlipDto
            {
                SalarySlipId = x.SalarySlipID, SalaryYear = x.SalaryYear, SalaryMonth = x.SalaryMonth, FileStatus = (SalarySlipFileStatus)x.FileStatus,
                SizeBytes = x.SizeBytes ?? 0, UploadedUtc = Db.Utc(x.UploadedUtc ?? DateTime.UtcNow)
            }).ToList();
        await AccessAuditAsync(cn, caller, null, null, SalarySlipAccessActions.List, AuditEventResult.Success, ct);
        return new SalarySlipListResponse
        {
            Items = items, HistoryMonths = months,
            CanDownload = caller.Has(Permissions.SalarySlipDownload) && await settings.GetBoolAsync(SettingKeys.SalarySlipDownloadEnabled, true, caller.EmployeeId, ct),
            OfflineCacheEnabled = await settings.GetBoolAsync(SettingKeys.SalarySlipOfflineCacheEnabled, false, caller.EmployeeId, ct),
            ServerTimeUtc = clock.UtcNow
        };
    }

    // ------------------------------------------------------------------ pdf
    private sealed class SlipRow
    {
        public int SalarySlipID { get; set; }
        public int EmployeeID { get; set; }
        public short SalaryYear { get; set; }
        public byte SalaryMonth { get; set; }
        public byte FileStatus { get; set; }
        public string? FileReference { get; set; }
        public string? FileSha256 { get; set; }
        public int? DepartmentID { get; set; }
    }

    public async Task<SalarySlipFile> PdfAsync(CallerContext caller, int slipId, string? disposition, string? grant, CancellationToken ct)
    {
        var attachment = string.Equals(disposition, SalarySlipDisposition.Attachment, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(disposition) && !attachment && !string.Equals(disposition, SalarySlipDisposition.Inline, StringComparison.OrdinalIgnoreCase))
            throw OrientApiException.Validation("disposition", "Use inline or attachment.");
        if (!caller.Has(Permissions.SalarySlipOwn)) throw OrientApiException.Forbidden("Permission salaryslip.own is required.");
        if (attachment)
        {
            if (!caller.Has(Permissions.SalarySlipDownload)) throw OrientApiException.Forbidden("Permission salaryslip.download is required to download.");
            if (!await settings.GetBoolAsync(SettingKeys.SalarySlipDownloadEnabled, true, caller.EmployeeId, ct))
                throw new OrientApiException(403, SalarySlipErrorCodes.DownloadDisabled, "Downloading salary slips is disabled.");
        }
        EnsureAvailable();
        using var cn = await factory.OpenAsync(ct);
        await EnsureGrantAsync(cn, caller, grant, ct);
        var slip = await cn.QuerySingleOrDefaultAsync<SlipRow>(new CommandDefinition("""
            SELECT s.SalarySlipID, s.EmployeeID, s.SalaryYear, s.SalaryMonth, s.FileStatus, v.FileReference, v.FileSha256, e.DepartmentID
            FROM dbo.AppSalarySlip AS s LEFT JOIN dbo.AppSalarySlipFileVersion AS v ON v.VersionID = s.CurrentVersionID
            JOIN dbo.AppEmployee AS e ON e.EmployeeID = s.EmployeeID
            WHERE s.SalarySlipID = @slipId
            """, new { slipId }, cancellationToken: ct));
        if (slip is null || slip.EmployeeID != caller.EmployeeId)
        {
            // Never reveal whether the slip exists: 404 + Denied audit + alert after repeated attempts.
            await AccessAuditAsync(cn, caller, null, slipId, SalarySlipAccessActions.Denied, AuditEventResult.Denied, ct);
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.SalarySlip, "PdfDenied", "SalarySlip", slipId.ToString(CultureInfo.InvariantCulture),
                AuditEventCategory.Security, AuditEventResult.Denied, AuditEventSeverity.High), cn, null, ct);
            var denied = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.AppSalarySlipAccessAudit WHERE EmployeeID = @me AND Result = 'Denied' AND AtUtc > DATEADD(HOUR, -24, SYSUTCDATETIME())
                """, new { me = caller.EmployeeId }, cancellationToken: ct));
            if (denied >= DeniedAlertThreshold)
                await OpsWriter.RaiseAlertAsync(cn, null, AlertType.SalarySlipAccessFailure, AlertSeverity.High, $"SalarySlipDenied:emp:{caller.EmployeeId}:{clock.TodayLocal():yyyyMMdd}",
                    "Repeated access to salary slips of others", $"{denied} requests for salary slips that do not belong to the employee within 24 h.",
                    caller.EmployeeId, caller.IsMobileSession() ? caller.DeviceId : null, caller.DepartmentId,
                    details: SecurityAlertNature.SuspectedManipulation + " (requests for another employee's salary slip)", ct: ct);
            throw OrientApiException.NotFound("Salary slip not found.");
        }
        if (slip.FileStatus != (byte)SalarySlipFileStatus.Available || slip.FileReference is null)
        {
            await AccessAuditAsync(cn, caller, slip.SalarySlipID, slipId, attachment ? SalarySlipAccessActions.Download : SalarySlipAccessActions.View, AuditEventResult.Failure, ct);
            if (slip.FileStatus == (byte)SalarySlipFileStatus.Damaged)
                throw new OrientApiException(409, SalarySlipErrorCodes.FileDamaged, "This salary slip file is damaged. HR has been informed.");
            throw OrientApiException.NotFound("Salary slip not found.");
        }

        var path = files.Resolve(slip.FileReference);
        byte[]? bytes = null;
        if (path is not null && File.Exists(path))
        {
            try { bytes = await File.ReadAllBytesAsync(path, ct); }
            catch (IOException ex) { logger.LogError(ex, "Salary slip {SlipId} could not be read", slip.SalarySlipID); }
        }
        var actual = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (bytes is null || actual != slip.FileSha256?.Trim())
        {
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppSalarySlip SET FileStatus = 3, UpdatedUtc = SYSUTCDATETIME() WHERE SalarySlipID = @id AND FileStatus = 1",
                new { id = slip.SalarySlipID }, cancellationToken: ct));
            await AccessAuditAsync(cn, caller, slip.SalarySlipID, slipId, attachment ? SalarySlipAccessActions.Download : SalarySlipAccessActions.View, AuditEventResult.Failure, ct);
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.SalarySlip, "FileDamaged", "SalarySlip", slip.SalarySlipID.ToString(CultureInfo.InvariantCulture),
                AuditEventCategory.Security, AuditEventResult.Failure, AuditEventSeverity.High) with
            { Metadata = new { missing = bytes is null, path = path is null ? "outside-root" : "ok" } }, cn, null, ct);
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.SalarySlipAccessFailure, AlertSeverity.High, $"SalarySlipDamaged:{slip.SalarySlipID}",
                "Salary slip file damaged or missing", $"Salary slip {slip.SalaryYear}-{slip.SalaryMonth:D2} of employee {slip.EmployeeID} failed the integrity check (SHA-256).",
                slip.EmployeeID, null, slip.DepartmentID, details: "Integrity check failed (file missing or hash mismatch); re-import the slip.", ct: ct);
            throw new OrientApiException(409, SalarySlipErrorCodes.FileDamaged, "This salary slip file is damaged. HR has been informed.");
        }
        await AccessAuditAsync(cn, caller, slip.SalarySlipID, slipId, attachment ? SalarySlipAccessActions.Download : SalarySlipAccessActions.View, AuditEventResult.Success, ct);
        return new SalarySlipFile(bytes, $"SalarySlip_{slip.SalaryYear:D4}-{slip.SalaryMonth:D2}.pdf", actual!, attachment);
    }
}
