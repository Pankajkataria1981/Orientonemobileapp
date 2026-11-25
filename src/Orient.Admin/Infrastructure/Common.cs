using System.Globalization;
using Microsoft.Extensions.Options;

namespace Orient.Admin.Infrastructure;

public sealed class MapOptions
{
    public const string Section = "Map";
    public string TileUrl { get; set; } = "";
    public string Attribution { get; set; } = "";
    public int MaxZoom { get; set; } = 19;
    public double DefaultLatitude { get; set; } = 28.6139;
    public double DefaultLongitude { get; set; } = 77.2090;
    public int DefaultZoom { get; set; } = 11;

    /// <summary>Origin (scheme://host[:port]) of the tile server, for the Content-Security-Policy img-src.</summary>
    public string? TileOrigin()
    {
        var probe = TileUrl.Replace("{s}", "a").Replace("{z}", "0").Replace("{x}", "0").Replace("{y}", "0").Replace("{r}", "");
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var u)) return null;
        var host = TileUrl.Contains("{s}") ? "*." + string.Join('.', u.Host.Split('.').Skip(1)) : u.Host;
        return $"{u.Scheme}://{host}{(u.IsDefaultPort ? "" : ":" + u.Port)}";
    }
}

public sealed class TrackingPushOptions
{
    public const string Section = "Tracking";
    public int PushIntervalSeconds { get; set; } = 15;
}

public sealed class PortalOptions
{
    public const string Section = "Portal";
    public int SessionMinutes { get; set; } = 30;
    public long LogoMaxBytes { get; set; } = 2 * 1024 * 1024;
    /// <summary>
    /// Security review L-05: SHA-256 of the organisation's release signing certificate(s) (as printed by
    /// <c>apksigner verify --print-certs</c>, colons optional). Uploaded APKs signed with any other certificate are refused.
    /// </summary>
    public string[] ReleaseSignerSha256 { get; set; } = Array.Empty<string>();
    /// <summary>Development only: accept any validly signed APK when no signer is configured.</summary>
    public bool AllowUnpinnedReleaseSigner { get; set; }
}

/// <summary>Organisation time zone conversions (business dates are IST by default; all stored instants are UTC).</summary>
public sealed class PortalTime
{
    private readonly TimeZoneInfo _zone;

    public PortalTime(IConfiguration config)
    {
        _zone = Find(config["Organisation:TimeZoneId"]) ?? Find("India Standard Time") ?? Find("Asia/Kolkata") ?? TimeZoneInfo.Utc;
    }

    public TimeZoneInfo Zone => _zone;
    public DateTime UtcNow => DateTime.UtcNow;
    public DateTime Today => ToLocal(DateTime.UtcNow).Date;

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _zone);
    public DateTime? ToLocal(DateTime? utc) => utc is null ? null : ToLocal(utc.Value);

    public DateTime ToUtc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), _zone);

    /// <summary>UTC instants [from, to) covering a local date range (inclusive dates).</summary>
    public (DateTime FromUtc, DateTime ToUtc) DayRangeUtc(DateTime fromLocalDate, DateTime toLocalDate) =>
        (ToUtc(fromLocalDate.Date), ToUtc(toLocalDate.Date.AddDays(1)));

    public string Format(DateTime? utc, string format = "dd-MMM-yyyy HH:mm") =>
        utc is null ? "—" : ToLocal(utc.Value).ToString(format, CultureInfo.InvariantCulture);

    private static TimeZoneInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { return null; }
    }
}

/// <summary>Paging request shared by all list pages (server-side paging + whitelisted sorting).</summary>
public class ListQuery
{
    private int _page = 1;
    private int _pageSize = 25;
    public int Page { get => _page; set => _page = value < 1 ? 1 : value; }
    public int PageSize { get => _pageSize; set => _pageSize = value is < 5 or > 200 ? 25 : value; }
    public string? Sort { get; set; }
    public bool Desc { get; set; }
    public int Offset => (Page - 1) * PageSize;

    /// <summary>Returns a whitelisted ORDER BY expression; unknown keys fall back to <paramref name="fallback"/>.</summary>
    public string OrderBy(IReadOnlyDictionary<string, string> allowed, string fallback)
    {
        if (Sort is not null && allowed.TryGetValue(Sort, out var col)) return col + (Desc ? " DESC" : " ASC");
        return fallback;
    }
}

public sealed class PagedList<T>
{
    public IReadOnlyList<T> Items { get; init; } = Array.Empty<T>();
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
    public int Total { get; init; }
    public int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));

    public static PagedList<T> From(IEnumerable<T> rows, ListQuery q, Func<T, int> totalSelector)
    {
        var list = rows.ToList();
        return new PagedList<T> { Items = list, Page = q.Page, PageSize = q.PageSize, Total = list.Count > 0 ? totalSelector(list[0]) : 0 };
    }
}

public sealed record SelectItem(string Value, string Text);

public static class Inv
{
    public static string D(double? v, string fmt = "0.######") => v?.ToString(fmt, CultureInfo.InvariantCulture) ?? "";
    public static string D(decimal? v, string fmt = "0.######") => v?.ToString(fmt, CultureInfo.InvariantCulture) ?? "";
}

public static class OptionsExtensions
{
    public static T Get<T>(this IServiceProvider sp) where T : class => sp.GetRequiredService<IOptions<T>>().Value;
}
