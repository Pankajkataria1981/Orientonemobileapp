using System.Data;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Domain;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

/// <summary>Departments, reporting locations (geofences) and device approval / revocation. Audited.</summary>
public sealed class OrganisationService(Db db, PortalAudit audit, ICurrentUser me, ISettingsProvider settings)
{
    public async Task<int> SaveDepartmentAsync(DepartmentForm f, CancellationToken ct)
    {
        if (f.ParentDepartmentID is not null && f.ParentDepartmentID == f.DepartmentID) throw new ReviewException("A department cannot be its own parent.");
        var p = new { f.DepartmentID, Code = f.DepartmentCode.Trim().ToUpperInvariant(), Name = f.DepartmentName.Trim(), f.DepartmentNameHindi, f.ParentDepartmentID, f.HeadEmployeeID, f.IsActive };
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                if (f.DepartmentID is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppDepartment (DepartmentCode, DepartmentName, DepartmentNameHindi, ParentDepartmentID, HeadEmployeeID, IsActive)
VALUES (@Code, @Name, @DepartmentNameHindi, @ParentDepartmentID, @HeadEmployeeID, @IsActive); SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "DepartmentCreated", "AppDepartment", id, null, p, ct);
                    return id;
                }
                var old = await cn.QuerySingleOrDefaultAsync<DepartmentForm>(new CommandDefinition(
                    "SELECT DepartmentID, DepartmentCode, DepartmentName, DepartmentNameHindi, ParentDepartmentID, HeadEmployeeID, IsActive FROM dbo.AppDepartment WHERE DepartmentID = @DepartmentID",
                    new { f.DepartmentID }, tx, cancellationToken: ct)) ?? throw new ReviewException("Department not found.");
                if (!f.IsActive && old.IsActive)
                {
                    var active = await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppEmployee WHERE DepartmentID = @DepartmentID AND IsActive = 1", new { f.DepartmentID }, tx, cancellationToken: ct));
                    if (active > 0) throw new ReviewException($"The department still has {active} active employee(s); move them first.");
                }
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppDepartment SET DepartmentCode = @Code, DepartmentName = @Name, DepartmentNameHindi = @DepartmentNameHindi, ParentDepartmentID = @ParentDepartmentID,
       HeadEmployeeID = @HeadEmployeeID, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME() WHERE DepartmentID = @DepartmentID", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "DepartmentUpdated", "AppDepartment", f.DepartmentID, old, p, ct);
                return f.DepartmentID.Value;
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("This department code already exists."); }
    }

    public async Task<int> SaveLocationAsync(LocationForm f, CancellationToken ct)
    {
        if (f.LocationType is not (1 or 2 or 5)) throw new ReviewException("Location type must be Office, Reporting place or Site.");
        if (!GeoMath.IsValidCoordinate((double)f.Latitude!.Value, (double)f.Longitude!.Value)) throw new ReviewException("Invalid coordinates.");
        var p = new { f.ReportingLocationID, Code = f.LocationCode.Trim().ToUpperInvariant(), Name = f.LocationName.Trim(), f.LocationNameHindi, f.LocationType, f.Address,
                      Lat = Math.Round(f.Latitude.Value, 6), Lon = Math.Round(f.Longitude.Value, 6), f.RadiusMeters, f.DepartmentID, f.IsActive };
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                if (f.ReportingLocationID is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppReportingLocation (LocationCode, LocationName, LocationNameHindi, LocationType, Address, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive)
VALUES (@Code, @Name, @LocationNameHindi, @LocationType, @Address, @Lat, @Lon, @RadiusMeters, @DepartmentID, @IsActive); SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "ReportingLocationCreated", "AppReportingLocation", id, null, p, ct);
                    return id;
                }
                var old = await cn.QuerySingleOrDefaultAsync<LocationForm>(new CommandDefinition(
                    "SELECT ReportingLocationID, LocationCode, LocationName, LocationType, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive FROM dbo.AppReportingLocation WHERE ReportingLocationID = @ReportingLocationID",
                    new { f.ReportingLocationID }, tx, cancellationToken: ct)) ?? throw new ReviewException("Location not found.");
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppReportingLocation SET LocationCode = @Code, LocationName = @Name, LocationNameHindi = @LocationNameHindi, LocationType = @LocationType,
       Address = @Address, Latitude = @Lat, Longitude = @Lon, RadiusMeters = @RadiusMeters, DepartmentID = @DepartmentID, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME()
WHERE ReportingLocationID = @ReportingLocationID", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "ReportingLocationUpdated", "AppReportingLocation", f.ReportingLocationID,
                    new { old.LocationCode, old.LocationName, old.LocationType, old.Latitude, old.Longitude, old.RadiusMeters, old.DepartmentID, old.IsActive }, p, ct);
                return f.ReportingLocationID.Value;
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("This location code already exists."); }
    }

    public async Task ApproveDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var d = await cn.QuerySingleOrDefaultAsync<(int EmployeeID, byte Status)>(new CommandDefinition(
                "SELECT EmployeeID, Status FROM dbo.AppDeviceRegistration WITH (UPDLOCK) WHERE DeviceID = @deviceId", new { deviceId }, tx, cancellationToken: ct));
            if (d == default) throw new ReviewException("Device not found.");
            if (d.Status == 1) throw new ReviewException("The device is already approved.");
            var max = await settings.GetIntAsync(SettingKeys.MaxDevicesPerEmployee, 1, d.EmployeeID, ct);
            var approved = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppDeviceRegistration WHERE EmployeeID = @e AND Status = 1 AND DeviceID <> @deviceId", new { e = d.EmployeeID, deviceId }, tx, cancellationToken: ct));
            if (approved >= max) throw new ReviewException($"The employee already has {approved} approved device(s) (MaxDevicesPerEmployee = {max}). Revoke the old device first.");
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppDeviceRegistration SET Status = 1, ApprovedUtc = SYSUTCDATETIME(), ApprovedByEmployeeID = @me, StatusReason = N'Approved in portal', UpdatedUtc = SYSUTCDATETIME()
WHERE DeviceID = @deviceId", new { deviceId, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "DeviceApproved", "AppDeviceRegistration", deviceId, new { Status = Labels(d.Status) }, new { Status = "Approved", d.EmployeeID }, ct);
        }, ct);
    }

    /// <summary>Revoke (status 2) or block (status 3): all refresh tokens of the device are revoked (usp_AppRefreshToken_RevokeAll).</summary>
    public async Task RevokeDeviceAsync(Guid deviceId, bool block, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var d = await cn.QuerySingleOrDefaultAsync<(int EmployeeID, byte Status)>(new CommandDefinition(
                "SELECT EmployeeID, Status FROM dbo.AppDeviceRegistration WITH (UPDLOCK) WHERE DeviceID = @deviceId", new { deviceId }, tx, cancellationToken: ct));
            if (d == default) throw new ReviewException("Device not found.");
            var status = (byte)(block ? 3 : 2);
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppDeviceRegistration SET Status = @status, RevokedUtc = SYSUTCDATETIME(), RevokedByEmployeeID = @me, StatusReason = @reason, UpdatedUtc = SYSUTCDATETIME()
WHERE DeviceID = @deviceId;
INSERT dbo.AppSecurityEvent (EventType, Severity, EmployeeID, DeviceID, IpAddress, Details) VALUES (@evt, 2, @emp, @deviceId, @ip, @reason);",
                new { status, me = me.EmployeeId, reason, deviceId, evt = block ? "DEVICE_BLOCKED" : "DEVICE_REVOKED", emp = d.EmployeeID, ip = me.IpAddress }, tx, cancellationToken: ct));
            var revoked = await cn.ExecuteScalarAsync<int>(new CommandDefinition("dbo.usp_AppRefreshToken_RevokeAll",
                new { EmployeeID = d.EmployeeID, DeviceID = deviceId, Reason = "DeviceRevoked" }, tx, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, block ? "DeviceBlocked" : "DeviceRevoked", "AppDeviceRegistration", deviceId,
                new { Status = Labels(d.Status) }, new { Status = block ? "Blocked" : "Revoked", Reason = reason, d.EmployeeID, RefreshTokensRevoked = revoked }, ct);
        }, ct);
    }

    private static string Labels(byte s) => Orient.Admin.Infrastructure.Labels.DeviceStatus(s);
}
