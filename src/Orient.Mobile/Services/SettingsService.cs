using System.Globalization;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services;

/// <summary>
/// Effective settings for this employee: downloaded with GET settings?knownVersion=, stored in the encrypted DB,
/// typed through <see cref="SettingsSnapshot"/> with documented defaults. Employees cannot edit them.
/// When offline/outdated, the cached version keeps being used and its version is stamped on transactions.
/// </summary>
public sealed class SettingsService
{
    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly ILogger<SettingsService> _log;
    private SettingsSnapshot _current = SettingsSnapshot.Defaults;
    private bool _loaded;

    public event EventHandler<SettingsSnapshot>? Changed;

    public SettingsService(LocalDatabase db, ApiClient api, ILogger<SettingsService> log)
    {
        _db = db;
        _api = api;
        _log = log;
    }

    public SettingsSnapshot Current => _current;

    public async Task<SettingsSnapshot> GetAsync()
    {
        if (!_loaded) await LoadAsync();
        return _current;
    }

    public async Task LoadAsync()
    {
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalSetting>().ToListAsync();
        var version = rows.Count == 0 ? 0 : rows.Max(r => r.Version);
        _current = new SettingsSnapshot(version, rows.ToDictionary(r => r.Key, r => r.Value));
        _loaded = true;
    }

    /// <summary>Downloads settings if the server has a newer version. Returns true when settings changed.</summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        if (!_loaded) await LoadAsync();
        var route = $"{ApiRoutes.Settings.Get}?knownVersion={_current.Version.ToString(CultureInfo.InvariantCulture)}";
        var resp = await _api.GetAsync<SettingsResponse>(route, ct: ct);
        if (resp == null || resp.NotModified || (resp.Version == _current.Version && _current.Version != 0)) return false;

        var conn = await _db.GetAsync();
        var now = DateTime.UtcNow;
        await conn.RunInTransactionAsync(tx =>
        {
            tx.DeleteAll<LocalSetting>();
            foreach (var kv in resp.Values)
                tx.Insert(new LocalSetting { Key = kv.Key, Value = kv.Value, Version = resp.Version, DownloadedUtc = now });
            if (resp.Values.Count == 0) // keep the version even when the server returns no overrides
                tx.Insert(new LocalSetting { Key = "__version", Value = "", Version = resp.Version, DownloadedUtc = now });
        });
        _current = new SettingsSnapshot(resp.Version, resp.Values);
        _log.LogInformation("Settings updated to version {Version}", resp.Version);
        Changed?.Invoke(this, _current);
        return true;
    }

    /// <summary>Called when a heartbeat/status response reports a newer version.</summary>
    public bool IsOutdated(long serverVersion) => serverVersion > _current.Version;
}
