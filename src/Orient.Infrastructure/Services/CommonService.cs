using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

public sealed record StoredFile(Stream Content, string ContentType, string? Sha256, string FileName, DateTime LastModifiedUtc);

/// <summary>Settings, company profile/logo, app releases, activity timeline, notifications.</summary>
public sealed class CommonService(IngestionSupport s, IEvidenceStorage storage, IMemoryCache cache, EmployeeDirectory directory)
{
    // ------------------------------------------------------------------ Settings
    private async Task<HashSet<string>> VisibleKeysAsync(CancellationToken ct) =>
        (await cache.GetOrCreateAsync("orient:settings:visible", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            using var cn = await s.Factory.OpenAsync(ct);
            return (await cn.QueryAsync<string>(new CommandDefinition(
                "SELECT SettingKey FROM dbo.AppSettings WHERE ScopeType = 'Global' AND IsEmployeeVisible = 1", cancellationToken: ct)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }))!;

    /// <summary>Effective (Global → Department → Employee) employee-visible settings; NotModified when knownVersion is current.</summary>
    public async Task<SettingsResponse> SettingsAsync(CallerContext caller, long? knownVersion, CancellationToken ct)
    {
        var version = await s.Settings.GetVersionAsync(ct);
        var now = s.Clock.UtcNow;
        if (knownVersion == version) return new SettingsResponse { Version = version, GeneratedUtc = now, NotModified = true };
        var visible = await VisibleKeysAsync(ct);
        var all = await s.Settings.GetEffectiveAsync(caller.EmployeeId, ct);
        return new SettingsResponse
        {
            Version = version, GeneratedUtc = now,
            Values = all.Where(kv => visible.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
        };
    }

    // ------------------------------------------------------------------ Company
    private sealed class CompanyRow
    {
        public string CompanyName { get; set; } = "";
        public string? CompanyNameHindi { get; set; }
        public string? Tagline { get; set; }
        public string? Address { get; set; }
        public string? Phone { get; set; }
        public string? Email { get; set; }
        public string? Website { get; set; }
        public string? SupportContact { get; set; }
        public string? LogoPath { get; set; }
        public string? LogoSha256 { get; set; }
        public string? LogoContentType { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    private async Task<CompanyRow?> CompanyRowAsync(CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<CompanyRow>(new CommandDefinition("SELECT * FROM dbo.AppCompanyProfile WHERE CompanyProfileID = 1", cancellationToken: ct));
    }

    public async Task<CompanyProfileDto> CompanyAsync(CancellationToken ct)
    {
        var c = await CompanyRowAsync(ct) ?? throw OrientApiException.NotFound("Company profile is not configured.");
        return new CompanyProfileDto
        {
            CompanyName = c.CompanyName, CompanyNameHindi = c.CompanyNameHindi, Tagline = c.Tagline, Address = c.Address, Phone = c.Phone, Email = c.Email,
            Website = c.Website, SupportContact = c.SupportContact, LogoSha256 = string.IsNullOrEmpty(c.LogoPath) ? null : c.LogoSha256?.Trim(), UpdatedUtc = Db.Utc(c.UpdatedUtc)
        };
    }

    public async Task<StoredFile> LogoAsync(CancellationToken ct)
    {
        var c = await CompanyRowAsync(ct);
        if (c?.LogoPath is not { Length: > 0 } path || !storage.Exists(path)) throw OrientApiException.NotFound("No company logo has been uploaded.");
        return new StoredFile(storage.OpenRead(path), c.LogoContentType ?? "image/png", c.LogoSha256?.Trim(), "logo" + Path.GetExtension(path), Db.Utc(c.UpdatedUtc));
    }

    // ------------------------------------------------------------------ App releases
    private sealed class ReleaseRow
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
        public DateTime? PublishedUtc { get; set; }
    }

    public async Task<LatestAppResponse> LatestAppAsync(string? platform, int? versionCode, CancellationToken ct)
    {
        platform = string.IsNullOrWhiteSpace(platform) ? "android" : platform.Trim().ToLowerInvariant();
        using var cn = await s.Factory.OpenAsync(ct);
        var r = await cn.QueryFirstOrDefaultAsync<ReleaseRow>(new CommandDefinition("""
            SELECT TOP (1) ReleaseID, Platform, VersionName, VersionCode, MinSupportedVersionCode, Mandatory, ReleaseNotes, ReleaseNotesHindi, FileSizeBytes, Sha256,
                   DownloadPath, PublishedUtc
            FROM dbo.AppAppRelease WHERE Platform = @platform AND IsPublished = 1 AND WithdrawnUtc IS NULL ORDER BY VersionCode DESC
            """, new { platform = Db.Ansi(Db.Truncate(platform, 20), 20) }, cancellationToken: ct));
        if (r is null) return new LatestAppResponse();
        var installed = versionCode ?? 0;
        var available = r.VersionCode > installed;
        return new LatestAppResponse
        {
            UpdateAvailable = available,
            UpdateRequired = available && (installed < r.MinSupportedVersionCode || r.Mandatory),
            Release = new AppReleaseDto
            {
                ReleaseId = r.ReleaseID, Platform = r.Platform, VersionName = r.VersionName, VersionCode = r.VersionCode, MinSupportedVersionCode = r.MinSupportedVersionCode,
                Mandatory = r.Mandatory, ReleaseNotes = r.ReleaseNotes, ReleaseNotesHindi = r.ReleaseNotesHindi, FileSizeBytes = r.FileSizeBytes, Sha256 = r.Sha256.Trim(),
                // API route, never the storage path.
                DownloadPath = ApiRoutes.AppUpdate.Download.Replace("{releaseId}", r.ReleaseID.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                PublishedUtc = Db.Utc(r.PublishedUtc ?? DateTime.UtcNow)
            }
        };
    }

    public async Task<StoredFile> DownloadAppAsync(int releaseId, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var r = await cn.QuerySingleOrDefaultAsync<ReleaseRow>(new CommandDefinition("""
            SELECT ReleaseID, Platform, VersionName, VersionCode, MinSupportedVersionCode, Mandatory, FileSizeBytes, Sha256, DownloadPath, PublishedUtc
            FROM dbo.AppAppRelease WHERE ReleaseID = @releaseId AND IsPublished = 1 AND WithdrawnUtc IS NULL
            """, new { releaseId }, cancellationToken: ct));
        if (r is null || !storage.Exists(r.DownloadPath)) throw OrientApiException.NotFound("Release not found.");
        var safeName = new string(r.VersionName.Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_').ToArray());
        return new StoredFile(storage.OpenRead(r.DownloadPath), "application/vnd.android.package-archive", r.Sha256.Trim(), $"orient-{safeName}.apk",
            Db.Utc(r.PublishedUtc ?? DateTime.UtcNow));
    }

    // ------------------------------------------------------------------ Activity / notifications
    private sealed class ActivityRow
    {
        public long ActivityID { get; set; }
        public int EmployeeID { get; set; }
        public short ActivityType { get; set; }
        public DateTime OccurredUtc { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public byte? ReferenceType { get; set; }
        public Guid? ReferenceID { get; set; }
        public string Summary { get; set; } = "";
        public byte? VerificationStatus { get; set; }
        public int EvidenceCount { get; set; }
    }

    public async Task<IReadOnlyList<ActivityEventDto>> ActivityAsync(CallerContext caller, int? employeeId, DateTime? dateLocal, CancellationToken ct)
    {
        var subject = employeeId ?? caller.EmployeeId;
        if (subject != caller.EmployeeId) await directory.EnsureCanAccessAsync(caller, subject, Permissions.TrackingViewHistory, ct);
        var date = (dateLocal ?? s.Clock.TodayLocal()).Date;
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<ActivityRow>(new CommandDefinition("""
            SELECT TOP (2000) ActivityID, EmployeeID, ActivityType, OccurredUtc, Latitude, Longitude, ReferenceType, ReferenceID, Summary, VerificationStatus, EvidenceCount
            FROM dbo.AppActivityTimeline WHERE EmployeeID = @subject AND ActivityDateLocal = @date ORDER BY OccurredUtc
            """, new { subject, date }, cancellationToken: ct));
        if (subject != caller.EmployeeId)
            await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, subject, "Timeline", "AppActivityTimeline", date.ToString("yyyy-MM-dd"), caller.IpAddress, null, ct);
        return rows.Select(r => new ActivityEventDto
        {
            ActivityId = r.ActivityID, EmployeeId = r.EmployeeID, Type = (ActivityType)r.ActivityType, OccurredUtc = Db.Utc(r.OccurredUtc),
            Latitude = (double?)r.Latitude, Longitude = (double?)r.Longitude, ReferenceType = r.ReferenceType is null ? null : (OwnerType)r.ReferenceType,
            ReferenceId = r.ReferenceID, Summary = r.Summary, Status = r.VerificationStatus is null ? null : (VerificationStatus)r.VerificationStatus, EvidenceCount = r.EvidenceCount
        }).ToList();
    }

    public async Task<IReadOnlyList<NotificationDto>> NotificationsAsync(CallerContext caller, bool unreadOnly, int take, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<NotificationDto>(new CommandDefinition("""
            SELECT TOP (@take) NotificationID, Title, Body, CreatedUtc, IsRead, Category FROM dbo.AppNotification
            WHERE EmployeeID = @me AND (@unreadOnly = 0 OR IsRead = 0) AND (ExpiresUtc IS NULL OR ExpiresUtc > SYSUTCDATETIME())
            ORDER BY CreatedUtc DESC
            """, new { me = caller.EmployeeId, unreadOnly, take = Math.Clamp(take, 1, 500) }, cancellationToken: ct));
        return rows.Select(n => n with { CreatedUtc = Db.Utc(n.CreatedUtc) }).ToList();
    }

    public async Task MarkReadAsync(CallerContext caller, long id, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var n = await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.AppNotification SET IsRead = 1, ReadUtc = ISNULL(ReadUtc, SYSUTCDATETIME()) WHERE NotificationID = @id AND EmployeeID = @me",
            new { id, me = caller.EmployeeId }, cancellationToken: ct));
        if (n == 0) throw OrientApiException.NotFound("Notification not found.");
    }
}
