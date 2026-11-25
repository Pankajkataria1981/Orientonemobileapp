using System.Data;
using System.Globalization;
using System.Text;
using Dapper;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

public sealed record ReportResult(string ReportCode, DateTime GeneratedUtc, IReadOnlyList<string> Columns, IReadOnlyList<IDictionary<string, object?>> Rows);

/// <summary>
/// Read-only reports over the usp_Report_* procedures (JSON or CSV). Excel/PDF exports are produced by the Admin portal.
/// Data scope: 'all' sees everything; 'dept' is forced to the caller's department; 'team'/'self' are forced to the caller's department
/// and rows that carry an EmployeeID are filtered to the caller and direct reports.
/// </summary>
public sealed class ReportService(IngestionSupport s, EmployeeDirectory directory)
{
    public static readonly IReadOnlyDictionary<string, string> Procedures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["daily-attendance"] = "dbo.usp_Report_DailyAttendance",
        ["missing-attendance"] = "dbo.usp_Report_MissingAttendance",
        ["fuel-by-vehicle"] = "dbo.usp_Report_FuelByVehicle",
        ["visit-summary"] = "dbo.usp_Report_VisitSummary",
        ["gps-gaps"] = "dbo.usp_Report_GpsGaps",
        ["sync-health"] = "dbo.usp_Report_SyncHealth",
        ["dashboard-kpis"] = "dbo.usp_Dashboard_Kpis"
    };

    private static DateTime? D(IReadOnlyDictionary<string, string?> q, string key)
    {
        if (!q.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v)) return null;
        if (DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)) return d;
        throw OrientApiException.Validation(key, "Must be a date (yyyy-MM-dd) or ISO date-time.");
    }

    private static int? I(IReadOnlyDictionary<string, string?> q, string key)
    {
        if (!q.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v)) return null;
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : throw OrientApiException.Validation(key, "Must be an integer.");
    }

    public async Task<ReportResult> RunAsync(CallerContext caller, string reportCode, IReadOnlyDictionary<string, string?> q, bool export, CancellationToken ct)
    {
        if (!Procedures.TryGetValue(reportCode, out var proc)) throw OrientApiException.NotFound($"Unknown report '{reportCode}'. Known: {string.Join(", ", Procedures.Keys)}.");
        if (!caller.Has(Permissions.ReportView)) throw OrientApiException.Forbidden("Report permission required.");
        if (export && !caller.Has(Permissions.ReportExport)) throw OrientApiException.Forbidden("Export permission required.");

        var today = s.Clock.TodayLocal();
        int? dept = I(q, "departmentId");
        if (caller.DataScope != DataScopeRules.All)
        {
            if (dept is not null && dept != caller.DepartmentId) throw OrientApiException.Forbidden("You can only report on your own department.");
            dept = caller.DepartmentId ?? -1;
        }
        var p = new DynamicParameters();
        switch (reportCode.ToLowerInvariant())
        {
            case "daily-attendance":
            case "missing-attendance":
            case "dashboard-kpis":
                p.Add("DateLocal", (D(q, "dateLocal") ?? today).Date, DbType.Date);
                p.Add("DepartmentID", dept);
                break;
            case "fuel-by-vehicle":
            case "visit-summary":
                var from = (D(q, "fromLocal") ?? today.AddDays(-30)).Date;
                var to = (D(q, "toLocal") ?? today).Date;
                if (from > to || (to - from).TotalDays > 366) throw OrientApiException.Validation("fromLocal", "Invalid range (max 366 days).");
                p.Add("FromLocal", from, DbType.Date);
                p.Add("ToLocal", to, DbType.Date);
                if (reportCode.Equals("fuel-by-vehicle", StringComparison.OrdinalIgnoreCase)) p.Add("VehicleID", I(q, "vehicleId"));
                else
                {
                    var emp = I(q, "employeeId");
                    if (emp is not null) await directory.EnsureCanAccessAsync(caller, emp.Value, Permissions.ReportView, ct);
                    p.Add("EmployeeID", emp);
                }
                p.Add("DepartmentID", dept);
                break;
            case "gps-gaps":
                var subject = I(q, "employeeId") ?? throw OrientApiException.Validation("employeeId", "Is required.");
                await directory.EnsureCanAccessAsync(caller, subject, Permissions.TrackingViewHistory, ct);
                var toUtc = D(q, "toUtc") ?? s.Clock.UtcNow;
                var fromUtc = D(q, "fromUtc") ?? toUtc.AddDays(-1);
                if (fromUtc >= toUtc || (toUtc - fromUtc).TotalDays > 31) throw OrientApiException.Validation("fromUtc", "Invalid range (max 31 days).");
                p.Add("EmployeeID", subject);
                p.Add("FromUtc", fromUtc);
                p.Add("ToUtc", toUtc);
                p.Add("GapSeconds", I(q, "gapSeconds"));
                break;
            case "sync-health":
                p.Add("OnlyProblems", q.TryGetValue("onlyProblems", out var op) && (op == "1" || string.Equals(op, "true", StringComparison.OrdinalIgnoreCase)));
                p.Add("DepartmentID", dept);
                break;
        }

        using var cn = await s.Factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync(new CommandDefinition(proc, p, commandType: CommandType.StoredProcedure, commandTimeout: 120, cancellationToken: ct)))
            .Select(r => (IDictionary<string, object?>)new Dictionary<string, object?>((IDictionary<string, object?>)r, StringComparer.Ordinal)).ToList();

        // Security review L-07: aggregate reports (no EmployeeID per row, e.g. fuel-by-vehicle, dashboard-kpis) are department-wide
        // figures; a team/self-scoped caller must not see them. Fails closed for any future aggregate report as well.
        if (caller.DataScope is DataScopeRules.Team or DataScopeRules.Self && rows.Count > 0 && !rows[0].ContainsKey("EmployeeID"))
            throw OrientApiException.Forbidden($"The '{reportCode}' report shows department-wide totals and is not available for the '{caller.DataScope}' data scope.");
        if (caller.DataScope is DataScopeRules.Team or DataScopeRules.Self && rows.Count > 0 && rows[0].ContainsKey("EmployeeID"))
        {
            // design §1.3: "team" = the whole reporting hierarchy (dbo.fn_AppAccessibleEmployees, single scope source)
            var team = (await cn.QueryAsync<int>(new CommandDefinition(
                "SELECT EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me)", new { me = caller.EmployeeId }, cancellationToken: ct))).ToHashSet();
            team.Add(caller.EmployeeId);
            if (caller.DataScope == DataScopeRules.Self) team = new HashSet<int> { caller.EmployeeId };
            rows = rows.Where(r => r["EmployeeID"] is int id && team.Contains(id)).ToList();
        }
        var columns = rows.Count > 0 ? rows[0].Keys.ToList() : new List<string>();
        foreach (var r in rows)
            foreach (var k in r.Keys.ToList())
                if (r[k] is DateTime dt && dt.TimeOfDay != TimeSpan.Zero) r[k] = DateTime.SpecifyKind(dt, DateTimeKind.Utc);

        await OpsWriter.DataAccessAsync(cn, caller.EmployeeId, null, export ? "Export" : "Report", proc, reportCode, caller.IpAddress,
            Db.Truncate(string.Join("&", q.Select(kv => kv.Key + "=" + kv.Value)), 1000), ct);
        return new ReportResult(reportCode.ToLowerInvariant(), s.Clock.UtcNow, columns, rows);
    }

    /// <summary>RFC 4180 CSV with a UTF-8 BOM (Excel-friendly; Hindi names survive). Cells that start with = + - @ are prefixed with ' (CSV injection).</summary>
    public static byte[] ToCsv(ReportResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", r.Columns.Select(Cell)));
        foreach (var row in r.Rows)
            sb.AppendLine(string.Join(",", r.Columns.Select(c => Cell(Format(row.TryGetValue(c, out var v) ? v : null)))));
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    private static string Format(object? v) => v switch
    {
        null => "",
        DateTime d => d.TimeOfDay == TimeSpan.Zero && d.Kind != DateTimeKind.Utc ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    public static string Cell(string? value)
    {
        value ??= "";
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0]) && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) value = "'" + value;
        return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
