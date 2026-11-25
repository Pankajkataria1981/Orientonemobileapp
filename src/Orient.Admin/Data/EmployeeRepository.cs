using System.ComponentModel.DataAnnotations;
using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class EmployeeFilter : ListQuery
{
    public string? Search { get; set; }
    public int? DepartmentId { get; set; }
    public bool? Active { get; set; } = true;
    public bool PortalOnly { get; set; }
}

public sealed class EmployeeListRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? Designation { get; set; }
    public string? Mobile { get; set; }
    public string? ManagerName { get; set; }
    public bool IsFieldEmployee { get; set; }
    public bool IsActive { get; set; }
    public bool? IsPortalUser { get; set; }
    public bool? IsMobileUser { get; set; }
    public bool? MustChangePassword { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public DateTime? LastLoginUtc { get; set; }
    public string? Roles { get; set; }
    public int ApprovedDevices { get; set; }
    public int PendingDevices { get; set; }
    public int Total { get; set; }
}

public sealed class EmployeeForm
{
    public int? EmployeeID { get; set; }
    [Required, StringLength(30), RegularExpression("^[A-Za-z0-9_\\-\\.]+$", ErrorMessage = "Employee code: letters, digits, '.', '-', '_' only"), Display(Name = "Employee code")]
    public string EmployeeCode { get; set; } = "";
    [Required, StringLength(150), Display(Name = "Full name")] public string FullName { get; set; } = "";
    [StringLength(150)] public string? FullNameHindi { get; set; }
    public int? DepartmentID { get; set; }
    [StringLength(100)] public string? Designation { get; set; }
    [StringLength(20), RegularExpression(@"^[0-9+\- ]{6,20}$", ErrorMessage = "Mobile: digits, +, - and spaces")] public string? Mobile { get; set; }
    [StringLength(256), EmailAddress] public string? Email { get; set; }
    public int? ManagerEmployeeID { get; set; }
    [RegularExpression("^(en|hi|hi-Latn)$")] public string PreferredLanguage { get; set; } = "en";
    public bool IsFieldEmployee { get; set; } = true;
    [DataType(DataType.Date)] public DateTime? DateOfJoiningLocal { get; set; }
    public bool IsPortalUser { get; set; }
    public bool IsMobileUser { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public List<int> RoleIds { get; set; } = new();
    public List<int> LocationIds { get; set; } = new();
    public int? PrimaryLocationId { get; set; }
    public List<byte> Categories { get; set; } = new();
}

public sealed class DeviceRow
{
    public Guid DeviceID { get; set; }
    public int EmployeeID { get; set; }
    public string? EmployeeCode { get; set; }
    public string? FullName { get; set; }
    public byte Status { get; set; }
    public string Platform { get; set; } = "";
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? OsVersion { get; set; }
    public string? AppVersion { get; set; }
    public int? AppBuild { get; set; }
    public string? HardwareId { get; set; }
    public DateTime RegisteredUtc { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public string? RevokedBy { get; set; }
    public string? StatusReason { get; set; }
    public DateTime? LastLoginUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
    public int? LastClockSkewSeconds { get; set; }
    public int? PendingTransactions { get; set; }
    public int? PendingGpsPoints { get; set; }
    public int? PendingEvidence { get; set; }
    public long? LocalStorageBytes { get; set; }
    public DateTime? LastSuccessfulSyncUtc { get; set; }
    public string? LastSyncError { get; set; }
    public bool? LocationPermissionGranted { get; set; }
    public bool? BackgroundLocationGranted { get; set; }
    public bool? LocationServicesEnabled { get; set; }
    public bool? BatteryOptimizationIgnored { get; set; }
    public bool? MockLocationAppDetected { get; set; }
    public bool? DeveloperOptionsEnabled { get; set; }
    public bool? RootIndicators { get; set; }
    public bool? IsEmulator { get; set; }
    public bool? AutoTimeEnabled { get; set; }
    public byte? BatteryPercent { get; set; }
    public bool? IsCharging { get; set; }
    public string? NetworkType { get; set; }
    public int Total { get; set; }
}

public sealed class ResetRequestRow
{
    public long PasswordResetRequestID { get; set; }
    public int? EmployeeID { get; set; }
    public string EmployeeCodeEntered { get; set; } = "";
    public string? FullName { get; set; }
    public string? RegisteredMobile { get; set; }
    public string? EmployeeMobile { get; set; }
    public Guid? DeviceID { get; set; }
    public string? IpAddress { get; set; }
    public byte Status { get; set; }
    public DateTime RequestedUtc { get; set; }
    public string? HandledBy { get; set; }
    public DateTime? HandledUtc { get; set; }
    public string? Remarks { get; set; }
    public int Total { get; set; }
}

public sealed class EmployeeRepository(Db db)
{
    private static readonly Dictionary<string, string> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["code"] = "e.EmployeeCode", ["name"] = "e.FullName", ["dept"] = "d.DepartmentName", ["login"] = "c.LastLoginUtc"
    };

    public async Task<PagedList<EmployeeListRow>> ListAsync(EmployeeFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("s", string.IsNullOrWhiteSpace(f.Search) ? null : "%" + f.Search.Trim() + "%");
        p.Add("dept", f.DepartmentId); p.Add("active", f.Active); p.Add("portal", f.PortalOnly); p.Add("Offset", f.Offset); p.Add("PageSize", f.PageSize);
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<EmployeeListRow>(new CommandDefinition($@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, e.Designation, e.Mobile, m.FullName AS ManagerName, e.IsFieldEmployee, e.IsActive,
       c.IsPortalUser, c.IsMobileUser, c.MustChangePassword, c.LockoutEndUtc, c.LastLoginUtc,
       STUFF((SELECT N', ' + r.RoleName FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID WHERE ur.EmployeeID = e.EmployeeID ORDER BY r.RoleName
              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS Roles,
       (SELECT COUNT(*) FROM dbo.AppDeviceRegistration AS dv WHERE dv.EmployeeID = e.EmployeeID AND dv.Status = 1) AS ApprovedDevices,
       (SELECT COUNT(*) FROM dbo.AppDeviceRegistration AS dv WHERE dv.EmployeeID = e.EmployeeID AND dv.Status = 0) AS PendingDevices,
       COUNT(*) OVER () AS Total
FROM dbo.AppEmployee AS e
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppEmployee AS m ON m.EmployeeID = e.ManagerEmployeeID
LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID
WHERE {scope.Sql("e.EmployeeID")}
  AND (@s IS NULL OR e.EmployeeCode LIKE @s OR e.FullName LIKE @s OR e.Mobile LIKE @s OR e.Email LIKE @s)
  AND (@dept IS NULL OR e.DepartmentID = @dept) AND (@active IS NULL OR e.IsActive = @active) AND (@portal = 0 OR c.IsPortalUser = 1)
ORDER BY {f.OrderBy(Sorts, "e.FullName")}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<EmployeeListRow>.From(rows, f, r => r.Total);
    }

    public async Task<EmployeeForm?> GetFormAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var m = await cn.QueryMultipleAsync(new CommandDefinition(@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, e.Designation, e.Mobile, e.Email, e.ManagerEmployeeID,
       e.PreferredLanguage, e.IsFieldEmployee, e.DateOfJoiningLocal, e.IsActive, ISNULL(c.IsPortalUser, 0) AS IsPortalUser, ISNULL(c.IsMobileUser, 0) AS IsMobileUser
FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID WHERE e.EmployeeID = @id;
SELECT RoleID FROM dbo.AppUserRole WHERE EmployeeID = @id;
SELECT ReportingLocationID, IsPrimary FROM dbo.AppEmployeeLocation WHERE EmployeeID = @id;
SELECT Category FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @id;", new { id }, cancellationToken: ct));
        var f = await m.ReadSingleOrDefaultAsync<EmployeeForm>();
        if (f is null) return null;
        f.RoleIds = (await m.ReadAsync<int>()).ToList();
        var locs = (await m.ReadAsync<(int Id, bool Primary)>()).ToList();
        f.LocationIds = locs.Select(l => l.Id).ToList();
        f.PrimaryLocationId = locs.Where(l => l.Primary).Select(l => (int?)l.Id).FirstOrDefault();
        f.Categories = (await m.ReadAsync<byte>()).ToList();
        return f;
    }

    public async Task<(DateTime? LastLoginUtc, DateTime? LockoutEndUtc, bool MustChange, DateTime? PasswordChangedUtc, int FailedCount)?> CredentialInfoAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var r = await cn.QuerySingleOrDefaultAsync<(DateTime? A, DateTime? B, bool C, DateTime? D, int E)>(new CommandDefinition(
            "SELECT LastLoginUtc, LockoutEndUtc, MustChangePassword, PasswordChangedUtc, FailedCount FROM dbo.AppUserCredential WHERE EmployeeID = @id", new { id }, cancellationToken: ct));
        return r == default ? null : r;
    }

    public async Task<PagedList<DeviceRow>> DevicesAsync(int? employeeId, byte? status, string? search, DataScope scope, ListQuery q, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("employeeId", employeeId); p.Add("status", status); p.Add("Offset", q.Offset); p.Add("PageSize", q.PageSize);
        p.Add("s", string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%");
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<DeviceRow>(new CommandDefinition($@"
SELECT d.*, e.EmployeeCode, e.FullName, a.FullName AS ApprovedBy, r.FullName AS RevokedBy, COUNT(*) OVER () AS Total
FROM dbo.AppDeviceRegistration AS d
JOIN dbo.AppEmployee AS e ON e.EmployeeID = d.EmployeeID
LEFT JOIN dbo.AppEmployee AS a ON a.EmployeeID = d.ApprovedByEmployeeID
LEFT JOIN dbo.AppEmployee AS r ON r.EmployeeID = d.RevokedByEmployeeID
WHERE {scope.Sql("d.EmployeeID")} AND (@employeeId IS NULL OR d.EmployeeID = @employeeId) AND (@status IS NULL OR d.Status = @status)
  AND (@s IS NULL OR e.EmployeeCode LIKE @s OR e.FullName LIKE @s OR d.Model LIKE @s)
ORDER BY CASE WHEN d.Status = 0 THEN 0 ELSE 1 END, d.LastHeartbeatUtc DESC, d.RegisteredUtc DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<DeviceRow>.From(rows, q, r => r.Total);
    }

    public async Task<DeviceRow?> DeviceAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<DeviceRow>(new CommandDefinition(@"
SELECT d.*, e.EmployeeCode, e.FullName, a.FullName AS ApprovedBy, r.FullName AS RevokedBy
FROM dbo.AppDeviceRegistration AS d JOIN dbo.AppEmployee AS e ON e.EmployeeID = d.EmployeeID
LEFT JOIN dbo.AppEmployee AS a ON a.EmployeeID = d.ApprovedByEmployeeID LEFT JOIN dbo.AppEmployee AS r ON r.EmployeeID = d.RevokedByEmployeeID
WHERE d.DeviceID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<PagedList<ResetRequestRow>> ResetRequestsAsync(byte? status, DataScope scope, ListQuery q, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("status", status); p.Add("Offset", q.Offset); p.Add("PageSize", q.PageSize);
        // Requests with an unknown code (EmployeeID NULL) are only visible to "all" scope.
        var scopeSql = scope.IsAll ? "1 = 1" : "(r.EmployeeID IS NOT NULL AND " + scope.Sql("r.EmployeeID") + ")";
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<ResetRequestRow>(new CommandDefinition($@"
SELECT r.PasswordResetRequestID, r.EmployeeID, r.EmployeeCodeEntered, e.FullName, r.RegisteredMobile, e.Mobile AS EmployeeMobile, r.DeviceID, r.IpAddress,
       r.Status, r.RequestedUtc, h.FullName AS HandledBy, r.HandledUtc, r.Remarks, COUNT(*) OVER () AS Total
FROM dbo.AppPasswordResetRequest AS r
LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.EmployeeID
LEFT JOIN dbo.AppEmployee AS h ON h.EmployeeID = r.HandledByEmployeeID
WHERE {scopeSql} AND (@status IS NULL OR r.Status = @status)
ORDER BY CASE WHEN r.Status = 1 THEN 0 ELSE 1 END, r.RequestedUtc DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<ResetRequestRow>.From(rows, q, r => r.Total);
    }

    public async Task<int?> ResetRequestEmployeeAsync(long id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT EmployeeID FROM dbo.AppPasswordResetRequest WHERE PasswordResetRequestID = @id", new { id }, cancellationToken: ct));
    }
}
