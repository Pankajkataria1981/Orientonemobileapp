using Dapper;
using Orient.Application.Common;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>sync/status (server state of the phone's records) and sync/heartbeat (device diagnostics).</summary>
public sealed class SyncService(IngestionSupport s, DeviceService devices, Access.IPermissionResolver access)
{
    public async Task<SyncStatusResponse> StatusAsync(CallerContext caller, SyncStatusRequest req, CancellationToken ct)
    {
        var items = req?.Items ?? Array.Empty<SyncStatusQuery>();
        if (items.Count > RequestValidators.MaxSyncStatusItems) throw OrientApiException.Validation("items", $"At most {RequestValidators.MaxSyncStatusItems} items.");
        var result = new List<SyncStatusItem>(items.Count);
        using var cn = await s.Factory.OpenAsync(ct);
        foreach (var q in items.Where(i => i is not null).DistinctBy(i => (i.OwnerType, i.Id)))
        {
            if (!Enum.IsDefined(q.OwnerType)) throw OrientApiException.Validation("items.ownerType", "Unknown owner type.");
            var owner = await OwnerTables.GetAsync(cn, null, q.OwnerType, q.Id, ct);
            if (owner is null || owner.EmployeeId != caller.EmployeeId)
            {
                result.Add(new SyncStatusItem { OwnerType = q.OwnerType, Id = q.Id, Exists = false });
                continue;
            }
            result.Add(new SyncStatusItem
            {
                OwnerType = q.OwnerType, Id = q.Id, Exists = true, Status = owner.Status, Risk = owner.Risk,
                MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, null, q.OwnerType, q.Id, ct), ReviewerRemarks = owner.ReviewerRemarks
            });
        }
        return new SyncStatusResponse
        {
            Items = result, SettingsVersion = await s.Settings.GetVersionAsync(ct), ServerTimeUtc = s.Clock.UtcNow,
            AccessVersion = (await access.GetAsync(caller.EmployeeId, ct)).AccessVersion
        };
    }

    public async Task<DeviceHeartbeatResponse> HeartbeatAsync(CallerContext caller, DeviceHeartbeatRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        RequestValidators.Validate(req, now);
        if (req.DeviceId != caller.DeviceId) throw OrientApiException.Validation("deviceId", "deviceId must be the device this session is bound to.");
        var sig = req.Signals;
        using var cn = await s.Factory.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppDeviceRegistration
               SET LastHeartbeatUtc = @now, LastSeenUtc = @now, LastDeviceTimeUtc = @deviceTime, LastClockSkewSeconds = @skew,
                   PendingTransactions = @pt, PendingGpsPoints = @pg, PendingEvidence = @pe, LocalStorageBytes = @storage,
                   LastSuccessfulSyncUtc = @lastSync, LastSyncError = @lastError, LocationPermissionGranted = @locPerm, BackgroundLocationGranted = @bgPerm,
                   LocationServicesEnabled = @locSvc, BatteryOptimizationIgnored = @battOpt, MockLocationAppDetected = @mock, DeveloperOptionsEnabled = @dev,
                   RootIndicators = @root, IsEmulator = @emu, AutoTimeEnabled = @autoTime, BatteryPercent = @battery, IsCharging = @charging, NetworkType = @network,
                   AppVersion = ISNULL(NULLIF(@appVersion, ''), AppVersion), UpdatedUtc = @now
             WHERE DeviceID = @id AND EmployeeID = @emp
            """, new
        {
            now, deviceTime = req.DeviceTimeUtc, skew = (int)Math.Clamp((req.DeviceTimeUtc - now).TotalSeconds, int.MinValue, int.MaxValue),
            pt = req.PendingTransactions, pg = req.PendingGpsPoints, pe = req.PendingEvidence, storage = req.LocalStorageBytes, lastSync = req.LastSuccessfulSyncUtc,
            lastError = Db.Truncate(req.LastSyncError, 1000), locPerm = req.LocationPermissionGranted, bgPerm = req.BackgroundLocationGranted,
            locSvc = req.LocationServicesEnabled, battOpt = req.BatteryOptimizationIgnored, mock = sig.MockLocationAppDetected, dev = sig.DeveloperOptionsEnabled,
            root = sig.RootIndicators, emu = sig.IsEmulator, autoTime = sig.AutoTimeEnabled, battery = Db.Battery(sig.BatteryPercent), charging = sig.IsCharging,
            network = Db.Truncate(sig.NetworkType, 30), appVersion = Db.Truncate(req.AppVersion, 30), id = req.DeviceId, emp = caller.EmployeeId
        }, cancellationToken: ct));

        // ForceLogout when this session no longer has a live refresh token (administrator revoked it / password changed elsewhere).
        var liveTokens = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppRefreshToken WHERE EmployeeID = @emp AND SessionID = @sid AND RevokedUtc IS NULL AND ExpiresUtc > SYSUTCDATETIME()
            """, new { emp = caller.EmployeeId, sid = caller.SessionId }, cancellationToken: ct));
        var device = await cn.QuerySingleAsync<(byte Status, int? AppBuild, string? Platform)>(new CommandDefinition(
            "SELECT Status, AppBuild, Platform FROM dbo.AppDeviceRegistration WHERE DeviceID = @id", new { id = req.DeviceId }, cancellationToken: ct));
        var latest = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("""
            SELECT MAX(VersionCode) FROM dbo.AppAppRelease WHERE Platform = @platform AND IsPublished = 1 AND WithdrawnUtc IS NULL
            """, new { platform = Db.Ansi(device.Platform ?? "android", 20) }, cancellationToken: ct));
        devices.Invalidate(req.DeviceId);
        return new DeviceHeartbeatResponse
        {
            SettingsVersion = await s.Settings.GetVersionAsync(ct),
            DeviceStatus = (DeviceStatus)device.Status,
            ForceLogout = liveTokens == 0 || device.Status != (byte)DeviceStatus.Approved,
            UpdateAvailable = latest is { } l && l > (device.AppBuild ?? 0),
            ServerTimeUtc = now,
            // design §1.5: when this differs from the app's snapshot the app re-downloads access/me
            AccessVersion = (await access.GetAsync(caller.EmployeeId, ct)).AccessVersion
        };
    }
}
