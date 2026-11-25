using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>
/// The permission snapshot the app works with (GET access/me, stored in the encrypted DB).
/// <see cref="LegacyServer"/> = the server does not offer access/me yet (404): the app then shows the classic menu and
/// relies on server-side enforcement only.
/// </summary>
public sealed record AccessSnapshot(
    int AccessVersion,
    IReadOnlyList<string> Permissions,
    string DataScope,
    IReadOnlyList<MenuItemDto> Menu,
    DateTime ValidUntilUtc,
    DateTime DownloadedUtc,
    bool LegacyServer = false)
{
    private readonly HashSet<string> _set = new(Permissions, StringComparer.Ordinal);
    public IReadOnlySet<string> PermissionSet => _set;
    public bool Has(string permission) => _set.Contains(permission);
}

/// <summary>One tile on the Home screen.</summary>
public sealed record HomeMenuEntry(string Key, string Title, string Icon, string Route, int Order, int? Badge);

/// <summary>Why a page may not be opened.</summary>
public enum AccessDecision
{
    Allowed,
    /// <summary>The permission is not held (or no snapshot has been downloaded yet).</summary>
    Denied,
    /// <summary>Offline and the snapshot's ValidUntilUtc passed: only Pending Uploads, Settings and Inbox stay usable.</summary>
    SnapshotExpired
}

/// <summary>
/// Pure access rules for the app (design §1.5): dynamic menu, page guards (deep-link protection) and snapshot expiry.
/// Deny unless explicitly permitted. "Now" must come from the trusted clock; an untrusted clock (null) counts as expired.
/// </summary>
public static class AccessRules
{
    /// <summary>Menu keys the app implements (anything else the server sends is ignored).</summary>
    public static readonly IReadOnlySet<string> SupportedKeys = MenuMap.All.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>True when the snapshot may no longer be used offline. A null trusted time (clock moved back) is treated as expired.</summary>
    public static bool IsExpired(AccessSnapshot? snapshot, DateTime? trustedUtcNow)
    {
        if (snapshot == null || snapshot.LegacyServer) return false;
        if (trustedUtcNow is not DateTime now) return true;
        return now >= Utc(snapshot.ValidUntilUtc);
    }

    /// <summary>The server reports a different AccessVersion (or nothing is cached yet) ⇒ re-download access/me.</summary>
    public static bool NeedsRefresh(AccessSnapshot? cached, int? serverAccessVersion)
    {
        if (cached == null || cached.LegacyServer) return true;
        return serverAccessVersion is int v && v != cached.AccessVersion;
    }

    /// <summary>Periodic re-check (PermissionCacheExpiryMinutes) even when no version change was announced.</summary>
    public static bool RecheckDue(AccessSnapshot? cached, DateTime utcNow, int recheckMinutes) =>
        cached == null || recheckMinutes <= 0 || utcNow - Utc(cached.DownloadedUtc) >= TimeSpan.FromMinutes(recheckMinutes);

    public static AccessDecision CanOpen(string menuKey, AccessSnapshot? snapshot, DateTime? trustedUtcNow)
    {
        var def = MenuMap.Find(menuKey);
        if (def == null) return AccessDecision.Denied;
        if (snapshot is { LegacyServer: true }) return AccessDecision.Allowed;
        if (IsExpired(snapshot, trustedUtcNow) && !MenuMap.OfflineExpiredKeys.Contains(menuKey)) return AccessDecision.SnapshotExpired;
        if (def.AlwaysVisible) return AccessDecision.Allowed;
        if (snapshot == null) return AccessDecision.Denied;
        return def.IsVisibleFor(snapshot.PermissionSet) || snapshot.Menu.Any(m => m.Key == menuKey)
            ? AccessDecision.Allowed : AccessDecision.Denied;
    }

    /// <summary>Feature-level check inside a page (e.g. salaryslip.download, broadcast.schedule). Expired ⇒ false.</summary>
    public static bool Has(string permission, AccessSnapshot? snapshot, DateTime? trustedUtcNow)
    {
        if (snapshot == null) return false;
        if (snapshot.LegacyServer) return true; // server enforces; the app cannot know
        if (IsExpired(snapshot, trustedUtcNow)) return false;
        return snapshot.Has(permission);
    }

    /// <summary>
    /// Builds the Home tiles. DynamicMenuEnabled: the server's Menu (order, titles, badges) restricted to keys the app
    /// knows AND the snapshot permits; otherwise the app's own MenuMap filtered by the snapshot permissions.
    /// Expired snapshot ⇒ only Pending Uploads / Settings / Inbox. Pending Uploads and Settings are always present.
    /// </summary>
    public static IReadOnlyList<HomeMenuEntry> BuildMenu(AccessSnapshot? snapshot, bool dynamicMenuEnabled, DateTime? trustedUtcNow, bool hindi)
    {
        var expired = IsExpired(snapshot, trustedUtcNow);
        var result = new Dictionary<string, HomeMenuEntry>(StringComparer.Ordinal);

        if (snapshot is { LegacyServer: true })
        {
            foreach (var d in MenuMap.All) result[d.Key] = FromDefinition(d, hindi, null);
        }
        else if (snapshot != null)
        {
            if (dynamicMenuEnabled && snapshot.Menu.Count > 0)
            {
                foreach (var m in snapshot.Menu)
                {
                    var def = MenuMap.Find(m.Key);
                    if (def == null || result.ContainsKey(m.Key)) continue;
                    if (!def.AlwaysVisible && !def.IsVisibleFor(snapshot.PermissionSet)) continue; // menu must agree with permissions
                    var title = hindi ? (string.IsNullOrWhiteSpace(m.TitleHi) ? def.TitleHi : m.TitleHi) : (string.IsNullOrWhiteSpace(m.TitleEn) ? def.TitleEn : m.TitleEn);
                    result[m.Key] = new HomeMenuEntry(m.Key, title, string.IsNullOrWhiteSpace(m.Icon) ? def.Icon : m.Icon, def.Route,
                        m.Order != 0 ? m.Order : def.Order, m.Badge);
                }
            }
            else
            {
                foreach (var d in MenuMap.VisibleFor(snapshot.PermissionSet)) result[d.Key] = FromDefinition(d, hindi, null);
            }
        }

        foreach (var d in MenuMap.All.Where(d => d.AlwaysVisible))
            if (!result.ContainsKey(d.Key)) result[d.Key] = FromDefinition(d, hindi, null);

        IEnumerable<HomeMenuEntry> list = result.Values;
        if (expired) list = list.Where(e => MenuMap.OfflineExpiredKeys.Contains(e.Key));
        return list.OrderBy(e => e.Order).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
    }

    private static HomeMenuEntry FromDefinition(MenuDefinition d, bool hindi, int? badge) =>
        new(d.Key, hindi ? d.TitleHi : d.TitleEn, d.Icon, d.Route, d.Order, badge);

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime();
}
