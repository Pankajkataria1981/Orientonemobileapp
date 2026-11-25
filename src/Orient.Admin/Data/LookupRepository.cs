using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

/// <summary>Drop-down sources. Employee lists are always restricted to the viewer's data scope.</summary>
public sealed class LookupRepository(Db db, IScopeResolver scopes)
{
    public async Task<IReadOnlyList<SelectItem>> DepartmentsAsync(bool activeOnly = true, CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Code, string Name)>(new CommandDefinition(
            $"SELECT DepartmentID, DepartmentCode, DepartmentName FROM dbo.AppDepartment {(activeOnly ? "WHERE IsActive = 1" : "")} ORDER BY DepartmentName",
            cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), $"{r.Name} ({r.Code})")).ToList();
    }

    /// <summary>Employees inside the viewer's scope, optionally filtered by department.</summary>
    public async Task<IReadOnlyList<SelectItem>> EmployeesAsync(int? departmentId = null, bool activeOnly = true, CancellationToken ct = default)
    {
        var scope = await scopes.GetAsync(ct);
        var p = scope.AddTo(new DynamicParameters());
        p.Add("departmentId", departmentId);
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Code, string Name)>(new CommandDefinition($@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName FROM dbo.AppEmployee AS e
WHERE {scope.Sql("e.EmployeeID")} AND (@departmentId IS NULL OR e.DepartmentID = @departmentId) {(activeOnly ? "AND e.IsActive = 1" : "")}
ORDER BY e.FullName", p, cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), $"{r.Name} ({r.Code})")).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> ReportingLocationsAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Code, string Name)>(new CommandDefinition(
            "SELECT ReportingLocationID, LocationCode, LocationName FROM dbo.AppReportingLocation WHERE IsActive = 1 ORDER BY LocationName", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), $"{r.Name} ({r.Code})")).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> VehiclesAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Reg)>(new CommandDefinition(
            "SELECT VehicleID, RegistrationNumber FROM dbo.AppVehicleMaster WHERE IsActive = 1 ORDER BY RegistrationNormalized", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), r.Reg)).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> VisitTypesAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Name)>(new CommandDefinition(
            "SELECT VisitTypeID, VisitTypeName FROM dbo.AppVisitTypeMaster WHERE IsActive = 1 ORDER BY SortOrder, VisitTypeName", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), r.Name)).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> VisitPurposesAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Name)>(new CommandDefinition(
            "SELECT VisitPurposeID, PurposeName FROM dbo.AppVisitPurposeMaster WHERE IsActive = 1 ORDER BY SortOrder, PurposeName", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), r.Name)).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> PartiesAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Name, string? City)>(new CommandDefinition(
            "SELECT PartyID, PartyName, City FROM dbo.AppPartyMaster WHERE IsActive = 1 ORDER BY PartyName", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), r.City is null ? r.Name : $"{r.Name} — {r.City}")).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> RolesAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<(int Id, string Name, string Scope)>(new CommandDefinition(
            "SELECT RoleID, RoleName, DataScope FROM dbo.AppRole WHERE IsActive = 1 ORDER BY RoleName", cancellationToken: ct));
        return rows.Select(r => new SelectItem(r.Id.ToString(), $"{r.Name} (scope: {r.Scope})")).ToList();
    }
}
