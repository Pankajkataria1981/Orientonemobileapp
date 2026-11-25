using System.Data;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Orient.Application.Abstractions;
using Orient.Application.Security;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

public sealed record DeviceCheck(bool Exists, int EmployeeId, DeviceStatus Status, bool EmployeeActive);

/// <summary>Device trust: registration rules at login and the 60-second cached status check for every mobile request.</summary>
public sealed class DeviceService(IDbConnectionFactory factory, IMemoryCache cache, ISettingsProvider settings, IAuditWriter audit, Audit.IAuditEventWriter auditEvents)
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
    private static string Key(Guid id) => "orient:device:" + id.ToString("N");

    private sealed class CheckRow
    {
        public int EmployeeID { get; set; }
        public byte Status { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>Cached for 60 s (ARCHITECTURE §7). Each cache refresh also stamps LastSeenUtc (so it is written at most once a minute).</summary>
    public async Task<DeviceCheck> GetStatusAsync(Guid deviceId, CancellationToken ct)
    {
        if (cache.TryGetValue(Key(deviceId), out DeviceCheck? hit) && hit is not null) return hit;
        using var cn = await factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<CheckRow>(new CommandDefinition("""
            UPDATE dbo.AppDeviceRegistration SET LastSeenUtc = SYSUTCDATETIME() WHERE DeviceID = @deviceId;
            SELECT d.EmployeeID, d.Status, e.IsActive FROM dbo.AppDeviceRegistration AS d JOIN dbo.AppEmployee AS e ON e.EmployeeID = d.EmployeeID
            WHERE d.DeviceID = @deviceId;
            """, new { deviceId }, cancellationToken: ct));
        var check = row is null ? new DeviceCheck(false, 0, DeviceStatus.Revoked, false) : new DeviceCheck(true, row.EmployeeID, (DeviceStatus)row.Status, row.IsActive);
        cache.Set(Key(deviceId), check, CacheDuration);
        return check;
    }

    public void Invalidate(Guid deviceId) => cache.Remove(Key(deviceId));

    public async Task<DeviceRegistrationSettings> RegistrationSettingsAsync(int employeeId, CancellationToken ct) => new(
        await settings.GetBoolAsync(SettingKeys.AutoApproveFirstDevice, true, employeeId, ct),
        await settings.GetBoolAsync(SettingKeys.SingleDeviceRestriction, true, employeeId, ct),
        await settings.GetIntAsync(SettingKeys.MaxDevicesPerEmployee, 1, employeeId, ct));

    private sealed class DevRow
    {
        public Guid DeviceID { get; set; }
        public int EmployeeID { get; set; }
        public byte Status { get; set; }
    }

    /// <summary>Applies <see cref="DevicePolicy"/> and inserts/updates the device row. Returns the decision and the resulting device status.</summary>
    public async Task<(DeviceDecisionKind Decision, DeviceStatus Status)> RegisterAsync(IDbConnection cn, int employeeId, DeviceInfo d, string? ip, CancellationToken ct)
    {
        var existing = await cn.QuerySingleOrDefaultAsync<DevRow>(new CommandDefinition(
            "SELECT DeviceID, EmployeeID, Status FROM dbo.AppDeviceRegistration WHERE DeviceID = @id", new { id = d.DeviceId }, cancellationToken: ct));
        var mine = (await cn.QueryAsync<DevRow>(new CommandDefinition(
            "SELECT DeviceID, EmployeeID, Status FROM dbo.AppDeviceRegistration WHERE EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct)))
            .Select(x => new DeviceRow(x.DeviceID, x.EmployeeID, (DeviceStatus)x.Status)).ToList();
        var decision = DevicePolicy.Decide(d.DeviceId, employeeId,
            existing is null ? null : new DeviceRow(existing.DeviceID, existing.EmployeeID, (DeviceStatus)existing.Status), mine,
            await RegistrationSettingsAsync(employeeId, ct));

        var info = new
        {
            id = d.DeviceId, employeeId, platform = Db.Ansi(Db.Truncate(string.IsNullOrWhiteSpace(d.Platform) ? "android" : d.Platform.ToLowerInvariant(), 20), 20),
            manufacturer = Db.Truncate(d.Manufacturer, 100), model = Db.Truncate(d.Model, 100), os = Db.Truncate(d.OsVersion, 50),
            appVersion = Db.Truncate(d.AppVersion, 30), appBuild = d.AppBuild, hardwareId = Db.Truncate(d.HardwareId, 100), push = Db.Truncate(d.PushToken, 500)
        };
        switch (decision)
        {
            case DeviceDecisionKind.UseExisting:
            case DeviceDecisionKind.Pending:
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppDeviceRegistration SET Platform = @platform, Manufacturer = @manufacturer, Model = @model, OsVersion = @os,
                           AppVersion = @appVersion, AppBuild = @appBuild, HardwareId = ISNULL(@hardwareId, HardwareId), PushToken = ISNULL(@push, PushToken),
                           UpdatedUtc = SYSUTCDATETIME()
                    WHERE DeviceID = @id AND EmployeeID = @employeeId
                    """, info, cancellationToken: ct));
                return (decision, (DeviceStatus)existing!.Status);
            case DeviceDecisionKind.RegisterApproved:
            case DeviceDecisionKind.RegisterPending:
            case DeviceDecisionKind.RegisterPendingLimitReached:
                var status = decision == DeviceDecisionKind.RegisterApproved ? DeviceStatus.Approved : DeviceStatus.PendingApproval;
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppDeviceRegistration (DeviceID, EmployeeID, Status, Platform, Manufacturer, Model, OsVersion, AppVersion, AppBuild, HardwareId, PushToken,
                                                      ApprovedUtc, StatusReason)
                    VALUES (@id, @employeeId, @status, @platform, @manufacturer, @model, @os, @appVersion, @appBuild, @hardwareId, @push,
                            CASE WHEN @status = 1 THEN SYSUTCDATETIME() END, @reason)
                    """, new
                {
                    info.id, info.employeeId, status = (byte)status, info.platform, info.manufacturer, info.model, info.os, info.appVersion, info.appBuild,
                    info.hardwareId, info.push,
                    reason = decision switch
                    {
                        DeviceDecisionKind.RegisterApproved => "Auto-approved (first device / no restriction)",
                        DeviceDecisionKind.RegisterPendingLimitReached => "Device limit reached - awaiting administrator",
                        _ => "Awaiting administrator approval"
                    }
                }, cancellationToken: ct));
                await audit.WriteAsync(new AuditEntry("DeviceRegistered", "AppDeviceRegistration", d.DeviceId.ToString(), employeeId, "Device",
                    NewValues: $"{{\"Status\":\"{status}\",\"Model\":\"{Escape(d.Manufacturer)} {Escape(d.Model)}\",\"AppVersion\":\"{Escape(d.AppVersion)}\"}}", IpAddress: ip), ct);
                await auditEvents.TryWriteAsync(new Audit.AuditEventEntry
                {
                    Module = Audit.AuditModules.Device, Action = "DeviceRegistered", Category = AuditEventCategory.Device, EmployeeId = employeeId, DeviceId = d.DeviceId,
                    EntityType = "Device", EntityId = d.DeviceId.ToString(), IpAddress = ip, ApplicationVersion = d.AppVersion, OperatingSystemVersion = d.OsVersion,
                    NewValue = new { status = status.ToString(), manufacturer = d.Manufacturer, model = d.Model }
                }, ct);
                Invalidate(d.DeviceId);
                return (decision, status);
            default:
                return (decision, existing is null ? DeviceStatus.Revoked : (DeviceStatus)existing.Status);
        }
    }

    private static string Escape(string? s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
}
