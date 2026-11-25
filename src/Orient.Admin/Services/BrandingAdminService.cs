using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using Dapper;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Infrastructure;
using Orient.Infrastructure.Imaging;

namespace Orient.Admin.Services;

public sealed class CompanyForm
{
    [Required, StringLength(200)] public string CompanyName { get; set; } = "";
    [StringLength(200)] public string? CompanyNameHindi { get; set; }
    [StringLength(300)] public string? Tagline { get; set; }
    [StringLength(500)] public string? Address { get; set; }
    [StringLength(50)] public string? Phone { get; set; }
    [StringLength(256), EmailAddress] public string? Email { get; set; }
    [StringLength(256), Url] public string? Website { get; set; }
    [StringLength(300)] public string? SupportContact { get; set; }
}

public sealed class ReleaseRow
{
    public int ReleaseID { get; set; }
    public string Platform { get; set; } = "";
    public string VersionName { get; set; } = "";
    public int VersionCode { get; set; }
    public int MinSupportedVersionCode { get; set; }
    public bool Mandatory { get; set; }
    public string? ReleaseNotes { get; set; }
    public string? ReleaseNotesHindi { get; set; }
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string DownloadPath { get; set; } = "";
    public bool IsPublished { get; set; }
    public DateTime? PublishedUtc { get; set; }
    public DateTime? WithdrawnUtc { get; set; }
    public string? UploadedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ReleaseForm
{
    [Required, StringLength(30), RegularExpression(@"^[0-9A-Za-z.\-+]+$", ErrorMessage = "Version name: e.g. 1.2.0")] public string VersionName { get; set; } = "";
    [Range(1, int.MaxValue)] public int VersionCode { get; set; }
    [Range(0, int.MaxValue)] public int MinSupportedVersionCode { get; set; }
    public bool Mandatory { get; set; }
    [StringLength(2000)] public string? ReleaseNotes { get; set; }
    [StringLength(2000)] public string? ReleaseNotesHindi { get; set; }
    public bool PublishNow { get; set; }
}

/// <summary>Company profile + logo (validated/re-encoded with ImageAnalyzer, stored via IEvidenceStorage "branding") and APK releases ("releases").</summary>
public sealed class BrandingAdminService(
    Db db, PortalAudit audit, ICurrentUser me, IEvidenceStorage storage, BrandingService branding,
    IOptions<PortalOptions> portal, IOptions<EvidenceStorageOptions> evidence)
{
    public async Task SaveProfileAsync(CompanyForm f, CancellationToken ct)
    {
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<CompanyForm>(new CommandDefinition(
                "SELECT CompanyName, CompanyNameHindi, Tagline, Address, Phone, Email, Website, SupportContact FROM dbo.AppCompanyProfile WITH (UPDLOCK) WHERE CompanyProfileID = 1",
                transaction: tx, cancellationToken: ct));
            var p = new { f.CompanyName, f.CompanyNameHindi, f.Tagline, f.Address, f.Phone, f.Email, f.Website, f.SupportContact, me = me.EmployeeId };
            await cn.ExecuteAsync(new CommandDefinition(old is null
                ? @"INSERT dbo.AppCompanyProfile (CompanyProfileID, CompanyName, CompanyNameHindi, Tagline, Address, Phone, Email, Website, SupportContact, UpdatedByEmployeeID)
                    VALUES (1, @CompanyName, @CompanyNameHindi, @Tagline, @Address, @Phone, @Email, @Website, @SupportContact, @me)"
                : @"UPDATE dbo.AppCompanyProfile SET CompanyName = @CompanyName, CompanyNameHindi = @CompanyNameHindi, Tagline = @Tagline, Address = @Address, Phone = @Phone,
                    Email = @Email, Website = @Website, SupportContact = @SupportContact, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE CompanyProfileID = 1",
                p, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "CompanyProfileUpdated", "AppCompanyProfile", 1, old, f, ct);
        }, ct);
        branding.Invalidate();
    }

    public async Task SaveLogoAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) throw new ReviewException("Choose a PNG or JPEG file.");
        if (file.Length > portal.Value.LogoMaxBytes) throw new ReviewException($"The logo must be smaller than {portal.Value.LogoMaxBytes / 1024} KB.");
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            await file.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
        }
        var type = ImageAnalyzer.DetectType(bytes);
        if (type is not (DetectedFileType.Png or DetectedFileType.Jpeg)) throw new ReviewException("Only PNG or JPEG images are accepted (checked by file signature).");
        var inspection = ImageAnalyzer.Inspect(bytes, maxDimension: 1024, reencodeQuality: 92);
        if (!inspection.IsValid || inspection.Sanitized is null) throw new ReviewException(inspection.Error ?? "The image could not be processed.");

        var name = $"logo-{DateTime.UtcNow:yyyyMMddHHmmss}.jpg";
        var stored = await storage.SaveNamedAsync("branding", name, new MemoryStream(inspection.Sanitized), ct);
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<(string? Path, string? Sha)>(new CommandDefinition(
                "SELECT LogoPath, LogoSha256 FROM dbo.AppCompanyProfile WITH (UPDLOCK) WHERE CompanyProfileID = 1", transaction: tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppCompanyProfile SET LogoPath = @path, LogoSha256 = @sha, LogoContentType = 'image/jpeg', UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE CompanyProfileID = 1", new { path = stored.RelativePath, sha = stored.Sha256, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "CompanyLogoUpdated", "AppCompanyProfile", 1, new { LogoPath = old.Path, LogoSha256 = old.Sha },
                new { LogoPath = stored.RelativePath, LogoSha256 = stored.Sha256, stored.SizeBytes, inspection.Width, inspection.Height, OriginalType = type.ToString() }, ct);
        }, ct);
        branding.Invalidate();
    }

    public async Task<IReadOnlyList<ReleaseRow>> ReleasesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<ReleaseRow>(new CommandDefinition(@"
SELECT r.ReleaseID, r.Platform, r.VersionName, r.VersionCode, r.MinSupportedVersionCode, r.Mandatory, r.ReleaseNotes, r.ReleaseNotesHindi, r.FileSizeBytes,
       r.Sha256, r.DownloadPath, r.IsPublished, r.PublishedUtc, r.WithdrawnUtc, e.FullName AS UploadedBy, r.CreatedUtc
FROM dbo.AppAppRelease AS r LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.UploadedByEmployeeID ORDER BY r.VersionCode DESC", cancellationToken: ct))).ToList();
    }

    /// <summary>Validates (.apk extension, ZIP signature, AndroidManifest.xml entry, size cap), stores as releases/&lt;versionCode&gt;.apk, records SHA-256.</summary>
    public async Task<int> UploadReleaseAsync(ReleaseForm f, IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) throw new ReviewException("Choose the signed APK file.");
        if (!string.Equals(Path.GetExtension(file.FileName), ".apk", StringComparison.OrdinalIgnoreCase)) throw new ReviewException("The file must have the .apk extension.");
        var max = evidence.Value.MaxApkBytes > 0 ? evidence.Value.MaxApkBytes : 200L * 1024 * 1024;
        if (file.Length > max) throw new ReviewException($"The APK exceeds the size limit of {max / 1048576} MB.");
        if (f.MinSupportedVersionCode > f.VersionCode) throw new ReviewException("Minimum supported version code cannot be higher than the version code.");

        using (var cn = await db.OpenAsync(ct))
        {
            var exists = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppAppRelease WHERE Platform = 'android' AND VersionCode = @VersionCode", new { f.VersionCode }, cancellationToken: ct));
            if (exists > 0) throw new ReviewException($"A release with version code {f.VersionCode} already exists. Version codes must increase with every build.");
        }

        await using var stream = file.OpenReadStream();
        var head = new byte[8];
        var read = await stream.ReadAsync(head, ct);
        if (ImageAnalyzer.DetectType(head.AsSpan(0, read)) != DetectedFileType.Apk) throw new ReviewException("The file is not a ZIP/APK (signature check failed).");
        stream.Position = 0;
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry("AndroidManifest.xml") is null) throw new ReviewException("The archive has no AndroidManifest.xml — not an Android package.");
        }
        catch (InvalidDataException) { throw new ReviewException("The APK archive is corrupt."); }
        stream.Position = 0;
        var signer = CheckSigner(stream);

        var stored = await storage.SaveNamedAsync("releases", $"{f.VersionCode}.apk", stream, ct);
        return await db.InTransactionAsync(async (cn, tx) =>
        {
            var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppAppRelease (Platform, VersionName, VersionCode, MinSupportedVersionCode, Mandatory, ReleaseNotes, ReleaseNotesHindi, FileSizeBytes, Sha256,
       DownloadPath, IsPublished, PublishedUtc, UploadedByEmployeeID, SignerCertSha256)
VALUES ('android', @VersionName, @VersionCode, @MinSupportedVersionCode, @Mandatory, @ReleaseNotes, @ReleaseNotesHindi, @size, @sha, @path,
       @PublishNow, CASE WHEN @PublishNow = 1 THEN SYSUTCDATETIME() END, @me, @signer);
SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { f.VersionName, f.VersionCode, f.MinSupportedVersionCode, f.Mandatory, f.ReleaseNotes, f.ReleaseNotesHindi, size = stored.SizeBytes,
                      sha = stored.Sha256, path = stored.RelativePath, f.PublishNow, me = me.EmployeeId, signer }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "AppReleaseUploaded", "AppAppRelease", id, null,
                new { f.VersionName, f.VersionCode, f.MinSupportedVersionCode, f.Mandatory, Sha256 = stored.Sha256, stored.SizeBytes, stored.RelativePath, Published = f.PublishNow, SignerCertSha256 = signer }, ct);
            return id;
        }, ct);
    }

    /// <summary>
    /// Security review L-05: the APK must carry a valid v2/v3 signature by the organisation's pinned release certificate.
    /// Returns the signer certificate SHA-256 (lower-case hex).
    /// </summary>
    internal string CheckSigner(Stream apk)
    {
        var info = ApkSignatureReader.Read(apk);
        if (info.Signers.Count == 0)
            throw new ReviewException("The APK has no valid v2/v3 signature. Sign the release build with the organisation's keystore. " + info.Error);
        if (info.Signers.Any(s => !s.SignatureValid))
            throw new ReviewException("The APK signature does not verify — the file was altered after signing or is corrupt.");
        var pinned = NormaliseFingerprints(portal.Value.ReleaseSignerSha256);
        if (pinned.Count == 0)
        {
            if (!portal.Value.AllowUnpinnedReleaseSigner)
                throw new ReviewException("No release signing certificate is configured (Portal:ReleaseSignerSha256). Ask the system administrator to configure it before uploading releases.");
        }
        else if (info.Signers.FirstOrDefault(s => !pinned.Contains(s.CertificateSha256)) is { } other)
        {
            throw new ReviewException($"The APK is signed with certificate {other.CertificateSha256} ({other.Subject}), which is not the organisation's release certificate. Upload refused.");
        }
        return info.Signers[0].CertificateSha256;
    }

    internal static HashSet<string> NormaliseFingerprints(IEnumerable<string>? values) =>
        (values ?? Array.Empty<string>())
            .Select(v => new string(v.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant())
            .Where(v => v.Length == 64)
            .ToHashSet(StringComparer.Ordinal);

    public async Task SetPublishedAsync(int id, bool publish, CancellationToken ct)
    {
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<(bool IsPublished, int VersionCode)>(new CommandDefinition(
                "SELECT IsPublished, VersionCode FROM dbo.AppAppRelease WITH (UPDLOCK) WHERE ReleaseID = @id", new { id }, tx, cancellationToken: ct));
            if (old == default) throw new ReviewException("Release not found.");
            await cn.ExecuteAsync(new CommandDefinition(publish
                ? "UPDATE dbo.AppAppRelease SET IsPublished = 1, PublishedUtc = SYSUTCDATETIME(), WithdrawnUtc = NULL WHERE ReleaseID = @id"
                : "UPDATE dbo.AppAppRelease SET IsPublished = 0, WithdrawnUtc = SYSUTCDATETIME() WHERE ReleaseID = @id", new { id }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, publish ? "AppReleasePublished" : "AppReleaseWithdrawn", "AppAppRelease", id,
                new { old.IsPublished }, new { IsPublished = publish, old.VersionCode }, ct);
        }, ct);
    }
}
