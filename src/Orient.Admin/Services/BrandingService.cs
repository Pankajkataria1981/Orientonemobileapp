using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Orient.Admin.Data;

namespace Orient.Admin.Services;

public sealed class CompanyProfile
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
    public int? UpdatedByEmployeeID { get; set; }
}

/// <summary>Company name + logo for the header (AppCompanyProfile, cached 60 s, invalidated on edit).</summary>
public sealed class BrandingService(Db db, IMemoryCache cache, ILogger<BrandingService> logger)
{
    private const string Key = "portal:company";

    public async Task<CompanyProfile> GetAsync(CancellationToken ct = default)
    {
        if (cache.TryGetValue(Key, out CompanyProfile? p) && p is not null) return p;
        try
        {
            using var cn = await db.OpenAsync(ct);
            p = await cn.QuerySingleOrDefaultAsync<CompanyProfile>(new CommandDefinition(
                "SELECT CompanyName, CompanyNameHindi, Tagline, Address, Phone, Email, Website, SupportContact, LogoPath, LogoSha256, LogoContentType, UpdatedUtc, UpdatedByEmployeeID FROM dbo.AppCompanyProfile WHERE CompanyProfileID = 1",
                cancellationToken: ct)) ?? new CompanyProfile { CompanyName = "OrientOne" };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Company profile could not be loaded");
            return new CompanyProfile { CompanyName = "OrientOne" };
        }
        cache.Set(Key, p, TimeSpan.FromSeconds(60));
        return p;
    }

    public void Invalidate() => cache.Remove(Key);
}
