using System.ComponentModel.DataAnnotations;
using Dapper;
using Orient.Admin.Infrastructure;

namespace Orient.Admin.Data;

public sealed class MasterItemForm
{
    public int? Id { get; set; }
    [Required, StringLength(30), RegularExpression("^[A-Za-z0-9_\\-]+$", ErrorMessage = "Code: letters, digits, - and _ only")] public string Code { get; set; } = "";
    [Required, StringLength(100)] public string Name { get; set; } = "";
    [StringLength(100)] public string? NameHindi { get; set; }
    [Range(0, 100000)] public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class PartyForm
{
    public int? PartyID { get; set; }
    [StringLength(30)] public string? PartyCode { get; set; }
    [Required] public string PartyType { get; set; } = "Customer";
    [Required, StringLength(200)] public string PartyName { get; set; } = "";
    [StringLength(200)] public string? PartyNameHindi { get; set; }
    [StringLength(150)] public string? ContactPerson { get; set; }
    [StringLength(20)] public string? ContactPhone { get; set; }
    [StringLength(500)] public string? Address { get; set; }
    [StringLength(100)] public string? City { get; set; }
    [Range(-90, 90)] public decimal? Latitude { get; set; }
    [Range(-180, 180)] public decimal? Longitude { get; set; }
    [Range(10, 10000)] public int? RadiusMeters { get; set; }
    public int? DepartmentID { get; set; }
    public bool IsActive { get; set; } = true;
    public int Total { get; set; }

    public static readonly string[] Types = { "Customer", "Vendor", "Factory", "Site", "Government", "Bank", "Other" };
}

public sealed class MasterRepository(Db db)
{
    // kind: "type" | "purpose"
    public static (string Table, string Id, string Code, string Name, string Hindi) Map(string kind) => kind == "purpose"
        ? ("dbo.AppVisitPurposeMaster", "VisitPurposeID", "PurposeCode", "PurposeName", "PurposeNameHindi")
        : ("dbo.AppVisitTypeMaster", "VisitTypeID", "VisitTypeCode", "VisitTypeName", "VisitTypeNameHindi");

    public async Task<IReadOnlyList<MasterItemForm>> ItemsAsync(string kind, CancellationToken ct)
    {
        var m = Map(kind);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<MasterItemForm>(new CommandDefinition(
            $"SELECT {m.Id} AS Id, {m.Code} AS Code, {m.Name} AS Name, {m.Hindi} AS NameHindi, SortOrder, IsActive FROM {m.Table} ORDER BY SortOrder, {m.Name}",
            cancellationToken: ct))).ToList();
    }

    public async Task<MasterItemForm?> ItemAsync(string kind, int id, CancellationToken ct)
    {
        var m = Map(kind);
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<MasterItemForm>(new CommandDefinition(
            $"SELECT {m.Id} AS Id, {m.Code} AS Code, {m.Name} AS Name, {m.Hindi} AS NameHindi, SortOrder, IsActive FROM {m.Table} WHERE {m.Id} = @id",
            new { id }, cancellationToken: ct));
    }

    public async Task<PagedList<PartyForm>> PartiesAsync(string? search, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<PartyForm>(new CommandDefinition(@"
SELECT PartyID, PartyCode, PartyType, PartyName, PartyNameHindi, ContactPerson, ContactPhone, Address, City, Latitude, Longitude, RadiusMeters,
       DepartmentID, IsActive, COUNT(*) OVER () AS Total
FROM dbo.AppPartyMaster
WHERE (@s IS NULL OR PartyName LIKE @s OR PartyCode LIKE @s OR City LIKE @s)
ORDER BY IsActive DESC, PartyName OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { s = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%", q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<PartyForm>.From(rows, q, r => r.Total);
    }

    public async Task<PartyForm?> PartyAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<PartyForm>(new CommandDefinition(@"
SELECT PartyID, PartyCode, PartyType, PartyName, PartyNameHindi, ContactPerson, ContactPhone, Address, City, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive
FROM dbo.AppPartyMaster WHERE PartyID = @id", new { id }, cancellationToken: ct));
    }
}
