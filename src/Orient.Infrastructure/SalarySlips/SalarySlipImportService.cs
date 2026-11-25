using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Imaging;

namespace Orient.Infrastructure.SalarySlips;

public sealed record SalarySlipImportItemResult(string FileName, string Outcome, int? EmployeeId, int? SalarySlipId, string? Details);

public sealed record SalarySlipImportResult(int BatchId, int Total, int Imported, int Replaced, int Duplicates, int Invalid, int Unmapped,
    IReadOnlyList<SalarySlipImportItemResult> Items);

public sealed record MissingSalarySlipRow(int EmployeeId, string EmployeeCode, string FullName, int? DepartmentId, string? DepartmentName, SalarySlipFileStatus? SlipStatus);

/// <summary>
/// Salary-slip import (design §5) for the PORTAL (permission salaryslip.import). Actor = <see cref="CallerContext"/> built with
/// <see cref="ActorFactory.ForPortalAsync"/>. Sources: a zip stream (upload) or the server folder SalarySlipStorage:ImportPath.
/// File names: <c>&lt;CardNumber&gt;_&lt;YYYY&gt;-&lt;MM&gt;.pdf</c> or <c>&lt;CardNumber&gt;_&lt;YYYYMM&gt;.pdf</c>. Every file gets an
/// AppSalarySlipImportItem outcome (Imported, Replaced, DuplicateFile, DuplicateMonth, InvalidPdf, UnmappedCard, BadName);
/// nothing is silently skipped and source files are never deleted. A re-import of a month creates a new version (old kept).
/// </summary>
public sealed partial class SalarySlipImportService(IDbConnectionFactory factory, IAuditEventWriter audit, SalarySlipFileStore files,
    ILogger<SalarySlipImportService> logger)
{
    public const int MaxFilesPerBatch = 5000;
    public const long MaxZipUncompressedBytes = 4L * 1024 * 1024 * 1024;

    [GeneratedRegex(@"^(?<card>[A-Za-z0-9][A-Za-z0-9\-]{0,29})_(?<y>\d{4})-?(?<m>\d{2})\.pdf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>Parses the naming rule; null when the name does not match (BadName).</summary>
    public static (string Card, int Year, int Month)? ParseName(string fileName)
    {
        var m = NamePattern().Match(fileName ?? "");
        if (!m.Success) return null;
        var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        if (year is < 2000 or > 2100 || month is < 1 or > 12) return null;
        return (m.Groups["card"].Value, year, month);
    }

    private void EnsureAllowed(CallerContext actor)
    {
        if (!actor.Has(Permissions.SalarySlipImport)) throw OrientApiException.Forbidden("Permission salaryslip.import is required.");
        if (!files.IsConfigured) throw new OrientApiException(503, SalarySlipErrorCodes.FeatureUnavailable, "SalarySlipStorage:RootPath is not configured.");
    }

    public async Task<SalarySlipImportResult> ImportZipAsync(CallerContext actor, Stream zip, string sourceDescription, CancellationToken ct)
    {
        EnsureAllowed(actor);
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (entries.Count > MaxFilesPerBatch) throw OrientApiException.Validation("file", $"At most {MaxFilesPerBatch} files per import.");
        if (entries.Sum(e => e.Length) > MaxZipUncompressedBytes) throw OrientApiException.Validation("file", "The archive is too large when extracted.");
        return await RunAsync(actor, sourceDescription, entries.Select(e => (Name: Path.GetFileName(e.FullName), Size: e.Length,
            Open: (Func<Stream>)(() => e.Open()))), ct);
    }

    public async Task<SalarySlipImportResult> ImportFolderAsync(CallerContext actor, string? subFolder, CancellationToken ct)
    {
        EnsureAllowed(actor);
        if (string.IsNullOrWhiteSpace(files.ImportPath)) throw new OrientApiException(503, SalarySlipErrorCodes.FeatureUnavailable, "SalarySlipStorage:ImportPath is not configured.");
        var root = Path.GetFullPath(files.ImportPath).TrimEnd(Path.DirectorySeparatorChar);
        var folder = string.IsNullOrWhiteSpace(subFolder) ? root : Path.GetFullPath(Path.Combine(root, subFolder));
        if (!folder.Equals(root, StringComparison.OrdinalIgnoreCase) && !folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw OrientApiException.Validation("subFolder", "The folder must be inside the configured import folder.");
        if (!Directory.Exists(folder)) throw OrientApiException.NotFound("Import folder not found.");
        var paths = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly).Take(MaxFilesPerBatch + 1).ToList();
        if (paths.Count > MaxFilesPerBatch) throw OrientApiException.Validation("subFolder", $"At most {MaxFilesPerBatch} files per import.");
        return await RunAsync(actor, "server folder " + Path.GetFileName(folder), paths.Select(p => (Name: Path.GetFileName(p), Size: new FileInfo(p).Length,
            Open: (Func<Stream>)(() => File.OpenRead(p)))), ct);
    }

    private async Task<SalarySlipImportResult> RunAsync(CallerContext actor, string source, IEnumerable<(string Name, long Size, Func<Stream> Open)> items, CancellationToken ct)
    {
        int batchId;
        using (var cn = await factory.OpenAsync(ct))
            batchId = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                INSERT dbo.AppSalarySlipImportBatch (ByEmployeeID, SourceDescription) OUTPUT inserted.BatchID VALUES (@by, @source)
                """, new { by = actor.EmployeeId, source = Db.Truncate(source, 400) }, cancellationToken: ct));

        var results = new List<SalarySlipImportItemResult>();
        var seenMonths = new HashSet<(int, int, int)>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            SalarySlipImportItemResult r;
            string? sha = null;
            try { (r, sha) = await ImportOneAsync(actor, batchId, item.Name, item.Size, item.Open, seenMonths, ct); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Salary slip import of {File} failed", item.Name);
                r = new SalarySlipImportItemResult(item.Name, SalarySlipImportOutcomes.Damaged, null, null, "The file could not be read.");
            }
            results.Add(r);
            using var cn = await factory.OpenAsync(ct);
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppSalarySlipImportItem (BatchID, FileName, Outcome, EmployeeID, SalarySlipID, FileSha256, Details)
                VALUES (@batchId, @name, @outcome, @emp, @slip, @sha, @details)
                """, new
            {
                batchId, name = Db.Truncate(r.FileName, 260), outcome = Db.Ansi(r.Outcome, 20), emp = r.EmployeeId, slip = r.SalarySlipId,
                sha = Db.Ansi(sha, 64, true), details = Db.Truncate(r.Details, 1000)
            }, cancellationToken: ct));
        }

        var result = new SalarySlipImportResult(batchId, results.Count,
            results.Count(x => x.Outcome == SalarySlipImportOutcomes.Imported), results.Count(x => x.Outcome == SalarySlipImportOutcomes.Replaced),
            results.Count(x => x.Outcome is SalarySlipImportOutcomes.DuplicateFile or SalarySlipImportOutcomes.DuplicateMonth),
            results.Count(x => x.Outcome is SalarySlipImportOutcomes.InvalidPdf or SalarySlipImportOutcomes.Damaged or SalarySlipImportOutcomes.BadName),
            results.Count(x => x.Outcome == SalarySlipImportOutcomes.UnmappedCard), results);
        using (var cn = await factory.OpenAsync(ct))
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppSalarySlipImportBatch SET FinishedUtc = SYSUTCDATETIME(), Total = @Total, Imported = @Imported, Duplicates = @Duplicates, Invalid = @Invalid,
                       Unmapped = @Unmapped, Replaced = @Replaced
                WHERE BatchID = @BatchId
                """, result, cancellationToken: ct));
            await audit.WriteAsync(AuditEventEntry.For(actor, AuditModules.SalarySlip, "SlipsImported", "SalarySlipImportBatch", batchId.ToString(CultureInfo.InvariantCulture),
                AuditEventCategory.Admin) with
            {
                NewValue = new { result.Total, result.Imported, result.Replaced, result.Duplicates, result.Invalid, result.Unmapped }
            }, cn, null, ct);
        }
        return result;
    }

    private async Task<(SalarySlipImportItemResult Result, string? Sha)> ImportOneAsync(CallerContext actor, int batchId, string name, long size, Func<Stream> open,
        HashSet<(int, int, int)> seenMonths, CancellationToken ct)
    {
        var parsed = ParseName(name);
        if (parsed is null) return (new(name, SalarySlipImportOutcomes.BadName, null, null, "Expected <CardNumber>_<YYYY>-<MM>.pdf or <CardNumber>_<YYYYMM>.pdf."), null);
        if (size > files.MaxFileBytes) return (new(name, SalarySlipImportOutcomes.InvalidPdf, null, null, $"File larger than {files.MaxFileBytes / (1024 * 1024)} MB."), null);
        byte[] bytes;
        await using (var s = open())
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await s.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > files.MaxFileBytes) return (new(name, SalarySlipImportOutcomes.InvalidPdf, null, null, "File too large."), null);
            }
            bytes = ms.ToArray();
        }
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (bytes.Length == 0 || ImageAnalyzer.DetectType(bytes) != DetectedFileType.Pdf)
            return (new(name, SalarySlipImportOutcomes.InvalidPdf, null, null, "Not a PDF (missing %PDF header)."), sha);
        if (!ImageAnalyzer.IsPdfSafe(bytes))
            return (new(name, SalarySlipImportOutcomes.InvalidPdf, null, null, "The PDF contains active content (JavaScript, actions or embedded files)."), sha);

        var (card, year, month) = parsed.Value;
        using var cn0 = await factory.OpenAsync(ct);
        var duplicateOf = await cn0.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT TOP (1) SalarySlipID FROM dbo.AppSalarySlipFileVersion WHERE FileSha256 = @sha", new { sha = Db.Ansi(sha, 64, true) }, cancellationToken: ct));
        if (duplicateOf is not null) return (new(name, SalarySlipImportOutcomes.DuplicateFile, null, duplicateOf, "An identical file was imported before."), sha);
        var employeeId = await cn0.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT EmployeeID FROM dbo.AppEmployee WHERE CardNumber = @card", new { card }, cancellationToken: ct));
        if (employeeId is null) return (new(name, SalarySlipImportOutcomes.UnmappedCard, null, null, "No employee has this card number."), sha);
        if (!seenMonths.Add((employeeId.Value, year, month)))
            return (new(name, SalarySlipImportOutcomes.DuplicateMonth, employeeId, null, "Another file of this import is for the same employee and month."), sha);

        var relative = await files.SaveAsync(employeeId.Value, year, month, bytes, ct);
        var (slipId, replaced) = await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var existing = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("""
                SELECT SalarySlipID FROM dbo.AppSalarySlip WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @emp AND SalaryYear = @year AND SalaryMonth = @month
                """, new { emp = employeeId, year = (short)year, month = (byte)month }, tx, cancellationToken: ct));
            var id = existing ?? await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                INSERT dbo.AppSalarySlip (EmployeeID, CardNumberRef, SalaryYear, SalaryMonth, FileStatus, UploadedByEmployeeID)
                OUTPUT inserted.SalarySlipID VALUES (@emp, @card, @year, @month, 1, @by)
                """, new { emp = employeeId, card, year = (short)year, month = (byte)month, by = actor.EmployeeId }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppSalarySlipFileVersion SET IsCurrent = 0 WHERE SalarySlipID = @id AND IsCurrent = 1",
                new { id }, tx, cancellationToken: ct));
            var versionId = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                INSERT dbo.AppSalarySlipFileVersion (SalarySlipID, FileReference, FileSha256, SizeBytes, ImportBatchID, IsCurrent, CreatedByEmployeeID)
                OUTPUT inserted.VersionID VALUES (@id, @path, @sha, @size, @batchId, 1, @by)
                """, new { id, path = relative, sha = Db.Ansi(sha, 64, true), size = (long)bytes.Length, batchId, by = actor.EmployeeId }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppSalarySlip SET CurrentVersionID = @versionId, FileStatus = 1, CardNumberRef = @card, UpdatedUtc = SYSUTCDATETIME() WHERE SalarySlipID = @id
                """, new { versionId, card, id }, tx, cancellationToken: ct));
            return (id, existing is not null);
        }, ct);
        return (new(name, replaced ? SalarySlipImportOutcomes.Replaced : SalarySlipImportOutcomes.Imported, employeeId, slipId,
            replaced ? "New version; the previous file is kept." : null), sha);
    }

    /// <summary>Active employees with a card number but no available slip for the month (in the actor's scope). No card numbers returned.</summary>
    public async Task<IReadOnlyList<MissingSalarySlipRow>> MissingAsync(CallerContext actor, int year, int month, int? departmentId, CancellationToken ct)
    {
        if (!actor.HasAny(Permissions.SalarySlipImport, Permissions.SalarySlipAdmin, Permissions.SalarySlipUpload))
            throw OrientApiException.Forbidden("Salary slip administration permission is required.");
        if (month is < 1 or > 12 || year is < 2000 or > 2100) throw OrientApiException.Validation("month", "Invalid year/month.");
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<(int EmployeeID, string EmployeeCode, string FullName, int? DepartmentID, string? DepartmentName, byte? SlipStatus)>(new CommandDefinition(
            "dbo.usp_Report_SalarySlipMissing", new { SalaryYear = (short)year, SalaryMonth = (byte)month, DepartmentID = departmentId },
            commandType: CommandType.StoredProcedure, cancellationToken: ct))).ToList();
        var visible = actor.DataScope == DataScopeRules.All ? null
            : (await cn.QueryAsync<int>(new CommandDefinition("SELECT EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me)", new { me = actor.EmployeeId }, cancellationToken: ct))).ToHashSet();
        return rows.Where(r => visible is null || visible.Contains(r.EmployeeID))
            .Select(r => new MissingSalarySlipRow(r.EmployeeID, r.EmployeeCode, r.FullName, r.DepartmentID, r.DepartmentName,
                r.SlipStatus is null ? null : (SalarySlipFileStatus)r.SlipStatus)).ToList();
    }
}
