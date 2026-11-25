using System.Data;
using System.Globalization;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.DeviceSecurity;

namespace Orient.Admin.Services;

public sealed class SecurityFilter
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? EmployeeId { get; set; }
    public Guid? DeviceId { get; set; }
    public int? DepartmentId { get; set; }
    /// <summary>Audit | Login | Security | Connectivity | GpsIntegrity | Device | Alert</summary>
    public string? EventType { get; set; }
    /// <summary>Minimum severity 1..4.</summary>
    public byte? Severity { get; set; }
}

public sealed class SecurityKpis
{
    public int LoginFailures { get; set; }
    public int Lockouts { get; set; }
    public int RevokedDevices { get; set; }
    public int UnauthorizedRequests { get; set; }
    public int GpsGapAlerts { get; set; }
    public int DeviceLocationFailures { get; set; }
    public int ConnectivityLossEvents { get; set; }
    public int ConnectivityGapAlerts { get; set; }
    public int SuspectedMockLocations { get; set; }
    public int PermissionChanges { get; set; }
    public int SalarySlipAccessFailures { get; set; }
    public int SalarySlipVerificationFailures { get; set; }
    public int AttendanceAnomalies { get; set; }
    public int FuelExceptions { get; set; }
    public int SyncFailures { get; set; }
}

public sealed class SecurityTimelineRow
{
    public DateTime ServerUtc { get; set; }
    public DateTime? DeviceUtc { get; set; }
    public string Source { get; set; } = "";
    public string EventType { get; set; } = "";
    public byte Severity { get; set; }
    public string? Result { get; set; }
    public string? Details { get; set; }
    public int? EmployeeID { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? DeviceID { get; set; }
    public string? IpAddress { get; set; }
    public bool Offline { get; set; }

    /// <summary>Text shown to users (design §3: a connectivity loss is never given a cause).</summary>
    public string DisplayText => Source switch
    {
        "Connectivity" when ConnectivityEventTypes.IsLoss(EventType) => ConnectivityEventTypes.LossDisplayText,
        "Connectivity" => "Connectivity restored",
        "Alert" when short.TryParse(EventType, out var t) => Labels.AlertType(t),
        _ => EventType
    };
}

public sealed class ChainVerifyResult
{
    public bool IsValid { get; set; }
    public long RowsChecked { get; set; }
    public long? FirstBrokenAuditEventID { get; set; }
    public string? Problem { get; set; }
    public long? FromAuditEventID { get; set; }
    public long? ToAuditEventID { get; set; }
    public long? HeadAuditEventID { get; set; }
    public byte[]? HeadRowHash { get; set; }
    public bool? HeadMatches { get; set; }
    public string HeadHex => HeadRowHash is null ? "" : Convert.ToHexString(HeadRowHash).ToLowerInvariant();
}

/// <summary>
/// Security audit dashboard (design §3, §10; security.alerts): KPIs for a period, a merged event list and a per-employee investigation
/// timeline over AppAuditEvent, AppLoginAudit, AppSecurityEvent, AppConnectivityEvent, AppGPSIntegrityEvent, AppDeviceSecurityEvent and
/// AppAlert — always limited to the viewer's scope (fn_AppAccessibleEmployees; organisation-level rows without an employee only for
/// scope "all"). Every dashboard / investigation view is itself written to AppAuditEvent.
/// </summary>
public sealed class SecurityDashboardService(Db db, PortalActor actor, PortalTime time, IAuditEventWriter events, DataAccessLogger accessLog,
    DeviceSecurityService deviceSecurity)
{
    public static readonly string[] Sources = { "Audit", "Login", "Security", "Connectivity", "GpsIntegrity", "Device", "Alert" };
    private static readonly string[] LossTypes = ConnectivityEventTypes.All.Where(ConnectivityEventTypes.IsLoss).ToArray();
    private static readonly string[] LocationFailureTypes =
    {
        GpsIntegrityEventTypes.PermissionDenied, GpsIntegrityEventTypes.PermissionRevoked, GpsIntegrityEventTypes.LocationServiceOff,
        GpsIntegrityEventTypes.FixUnavailable, GpsIntegrityEventTypes.BackgroundRestricted, GpsIntegrityEventTypes.UpdateDelayed
    };

    /// <summary>Scope + filter predicate for a table's employee (and optional device) column.</summary>
    private static string F(string col, string? dev) =>
        $"(({col} IN (SELECT sae.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS sae)) OR ({col} IS NULL AND @all = 1 AND @emp IS NULL AND @dept IS NULL))" +
        $" AND (@emp IS NULL OR {col} = @emp) AND (@dept IS NULL OR {col} IN (SELECT de.EmployeeID FROM dbo.AppEmployee AS de WHERE de.DepartmentID = @dept))" +
        (dev is null ? " AND @dev IS NULL" : $" AND (@dev IS NULL OR {dev} = @dev)");

    public (DateTime FromLocal, DateTime ToLocal, DateTime FromUtc, DateTime ToUtc) Period(SecurityFilter f, int defaultDays = 7)
    {
        var toLocal = (f.To ?? time.Today).Date;
        var fromLocal = (f.From ?? toLocal.AddDays(-(defaultDays - 1))).Date;
        if (fromLocal > toLocal) (fromLocal, toLocal) = (toLocal, fromLocal);
        if ((toLocal - fromLocal).TotalDays > 366) fromLocal = toLocal.AddDays(-366);
        var (fu, tu) = time.DayRangeUtc(fromLocal, toLocal);
        return (fromLocal, toLocal, fu, tu);
    }

    private object Params(CallerContext caller, SecurityFilter f, DateTime fromUtc, DateTime toUtc, int take = 300) => new
    {
        me = caller.EmployeeId, all = caller.DataScope == DataScopeRules.All, emp = f.EmployeeId, dept = f.DepartmentId, dev = f.DeviceId,
        from = fromUtc, to = toUtc, source = Sources.Contains(f.EventType) ? f.EventType : null, sev = f.Severity is >= 1 and <= 4 ? f.Severity : null, take,
        lossTypes = LossTypes, locTypes = LocationFailureTypes
    };

    public async Task<SecurityKpis> KpisAsync(SecurityFilter f, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleAsync<SecurityKpis>(new CommandDefinition($@"
SELECT
 (SELECT COUNT(*) FROM dbo.AppLoginAudit AS l WHERE l.AttemptUtc >= @from AND l.AttemptUtc < @to AND l.Result IN (1, 2, 3, 4, 5, 6) AND {F("l.EmployeeID", "l.DeviceID")}) AS LoginFailures,
 (SELECT COUNT(*) FROM dbo.AppSecurityEvent AS s WHERE s.OccurredUtc >= @from AND s.OccurredUtc < @to AND s.EventType = 'ACCOUNT_LOCKED' AND {F("s.EmployeeID", "s.DeviceID")}) AS Lockouts,
 (SELECT COUNT(*) FROM dbo.AppDeviceRegistration AS d WHERE d.RevokedUtc >= @from AND d.RevokedUtc < @to AND d.Status IN (2, 3) AND {F("d.EmployeeID", "d.DeviceID")}) AS RevokedDevices,
 (SELECT COUNT(*) FROM dbo.AppAuditEvent AS a WHERE a.ServerReceivedTimeUtc >= @from AND a.ServerReceivedTimeUtc < @to AND a.EventResult = 'Denied' AND {F("a.EmployeeID", "a.DeviceID")}) AS UnauthorizedRequests,
 (SELECT COUNT(*) FROM dbo.AppAlert AS al WHERE al.FirstSeenUtc >= @from AND al.FirstSeenUtc < @to AND al.AlertType = 20 AND {F("al.EmployeeID", "al.DeviceID")}) AS GpsGapAlerts,
 (SELECT COUNT(*) FROM dbo.AppGPSIntegrityEvent AS g WHERE g.ServerReceivedUtc >= @from AND g.ServerReceivedUtc < @to AND g.Source = 'D' AND g.EventType IN @locTypes AND {F("g.EmployeeID", "g.DeviceID")}) AS DeviceLocationFailures,
 (SELECT COUNT(*) FROM dbo.AppConnectivityEvent AS c WHERE c.ServerReceivedUtc >= @from AND c.ServerReceivedUtc < @to AND c.EventType IN @lossTypes AND {F("c.EmployeeID", "c.DeviceID")}) AS ConnectivityLossEvents,
 (SELECT COUNT(*) FROM dbo.AppAlert AS al WHERE al.FirstSeenUtc >= @from AND al.FirstSeenUtc < @to AND al.AlertType = 19 AND {F("al.EmployeeID", "al.DeviceID")}) AS ConnectivityGapAlerts,
 (SELECT COUNT(*) FROM dbo.AppGPSIntegrityEvent AS g WHERE g.ServerReceivedUtc >= @from AND g.ServerReceivedUtc < @to AND (g.EventType = 'MockLocationFlag' OR g.RiskLevel >= 3) AND {F("g.EmployeeID", "g.DeviceID")}) AS SuspectedMockLocations,
 (SELECT COUNT(*) FROM dbo.AppAuditEvent AS a WHERE a.ServerReceivedTimeUtc >= @from AND a.ServerReceivedTimeUtc < @to AND a.ModuleName = 'Access'
     AND a.ActionName IN ('UserAccessChanged', 'RolePermissionsChanged') AND a.EventResult = 'Success'
     AND ((a.EntityType = 'Employee' AND {F("TRY_CONVERT(INT, a.EntityID)", null)}) OR (a.EntityType = 'Role' AND @all = 1 AND @emp IS NULL AND @dept IS NULL AND @dev IS NULL))) AS PermissionChanges,
 (SELECT COUNT(*) FROM dbo.AppSalarySlipAccessAudit AS sa WHERE sa.AtUtc >= @from AND sa.AtUtc < @to AND sa.Result IN ('Denied', 'Failure') AND {F("sa.EmployeeID", "sa.DeviceID")}) AS SalarySlipAccessFailures,
 (SELECT COUNT(*) FROM dbo.AppSalarySlipVerificationAudit AS sv WHERE sv.AttemptUtc >= @from AND sv.AttemptUtc < @to AND sv.Result IN ('Failure', 'Locked') AND {F("sv.EmployeeID", "sv.DeviceID")}) AS SalarySlipVerificationFailures,
 (SELECT COUNT(*) FROM dbo.AppAttendance AS at WHERE at.ServerReceivedUtc >= @from AND at.ServerReceivedUtc < @to AND (at.VerificationStatus IN (3, 4) OR at.RiskLevel >= 3) AND {F("at.EmployeeID", "at.DeviceID")}) AS AttendanceAnomalies,
 (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS fu WHERE fu.ServerReceivedUtc >= @from AND fu.ServerReceivedUtc < @to AND (fu.VerificationStatus IN (3, 4) OR fu.RiskLevel >= 3) AND {F("fu.EmployeeID", "fu.DeviceID")}) AS FuelExceptions,
 (SELECT COUNT(*) FROM dbo.AppSyncAudit AS sy WHERE sy.ServerReceivedUtc >= @from AND sy.ServerReceivedUtc < @to AND (sy.HttpStatus >= 400 OR sy.ItemsRejected > 0) AND {F("sy.EmployeeID", "sy.DeviceID")}) AS SyncFailures",
            Params(caller, f, fromUtc, toUtc), cancellationToken: ct, commandTimeout: 120));
    }

    public async Task<IReadOnlyList<SecurityTimelineRow>> TimelineAsync(SecurityFilter f, DateTime fromUtc, DateTime toUtc, int take, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<SecurityTimelineRow>(new CommandDefinition($@"
SELECT TOP (@take) x.ServerUtc, x.DeviceUtc, x.Source, x.EventType, x.Severity, x.Result, x.Details, x.EmployeeID,
       e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName, x.DeviceID, x.IpAddress, x.Offline
FROM (
    SELECT a.ServerReceivedTimeUtc AS ServerUtc, a.DeviceEventTimeUtc AS DeviceUtc, 'Audit' AS Source, CAST(a.ModuleName + '/' + a.ActionName AS NVARCHAR(200)) AS EventType,
           a.EventSeverity AS Severity, CAST(a.EventResult AS NVARCHAR(20)) AS Result,
           CAST(ISNULL(a.EntityType + N' ', N'') + ISNULL(a.EntityID, N'') + N' · ' + a.EventCategory AS NVARCHAR(2000)) AS Details,
           a.EmployeeID, a.DeviceID, CAST(a.IPAddress AS NVARCHAR(45)) AS IpAddress, a.OfflineEventFlag AS Offline
    FROM dbo.AppAuditEvent AS a WHERE a.ServerReceivedTimeUtc >= @from AND a.ServerReceivedTimeUtc < @to AND {F("a.EmployeeID", "a.DeviceID")}
    UNION ALL
    SELECT l.AttemptUtc, NULL, 'Login', CAST(N'Login (' + l.Channel + N')' AS NVARCHAR(200)),
           CAST(CASE WHEN l.Result IN (0, 7, 8) THEN 1 WHEN l.Result = 2 THEN 3 ELSE 2 END AS TINYINT),
           CAST(CASE WHEN l.Result IN (0, 7, 8) THEN N'Success' ELSE N'Failure' END AS NVARCHAR(20)),
           CAST(N'Result ' + CAST(l.Result AS NVARCHAR(3)) + N' · code entered ' + l.EmployeeCodeEntered + ISNULL(N' · ' + l.Details, N'') AS NVARCHAR(2000)),
           l.EmployeeID, l.DeviceID, CAST(l.IpAddress AS NVARCHAR(45)), CAST(CASE WHEN l.Channel = 'offline' THEN 1 ELSE 0 END AS BIT)
    FROM dbo.AppLoginAudit AS l WHERE l.AttemptUtc >= @from AND l.AttemptUtc < @to AND {F("l.EmployeeID", "l.DeviceID")}
    UNION ALL
    SELECT s.OccurredUtc, NULL, 'Security', CAST(s.EventType AS NVARCHAR(200)), s.Severity, NULL, CAST(s.Details AS NVARCHAR(2000)), s.EmployeeID, s.DeviceID,
           CAST(s.IpAddress AS NVARCHAR(45)), CAST(0 AS BIT)
    FROM dbo.AppSecurityEvent AS s WHERE s.OccurredUtc >= @from AND s.OccurredUtc < @to AND {F("s.EmployeeID", "s.DeviceID")}
    UNION ALL
    SELECT c.ServerReceivedUtc, c.DeviceTimeUtc, 'Connectivity', CAST(c.EventType AS NVARCHAR(200)), CAST(CASE WHEN c.EventType IN @lossTypes THEN 2 ELSE 1 END AS TINYINT), NULL,
           CAST(ISNULL(N'network ' + c.NetworkType, N'') + ISNULL(N' · pending sync ' + CAST(c.SyncPendingCount AS NVARCHAR(10)), N'') + ISNULL(N' · battery ' + CAST(c.BatteryPercent AS NVARCHAR(3)) + N'%', N'')
                + ISNULL(N' · device diagnostic: ' + c.Diagnostic, N'') AS NVARCHAR(2000)),
           c.EmployeeID, c.DeviceID, NULL, CAST(0 AS BIT)
    FROM dbo.AppConnectivityEvent AS c WHERE c.ServerReceivedUtc >= @from AND c.ServerReceivedUtc < @to AND {F("c.EmployeeID", "c.DeviceID")}
    UNION ALL
    SELECT g.ServerReceivedUtc, g.DeviceTimeUtc, 'GpsIntegrity', CAST(g.EventType AS NVARCHAR(200)),
           CAST(CASE WHEN g.RiskLevel >= 4 THEN 3 WHEN g.RiskLevel = 3 THEN 2 ELSE 1 END AS TINYINT), NULL,
           CAST(N'risk ' + CAST(g.RiskLevel AS NVARCHAR(1)) + N' · source ' + CASE g.Source WHEN 'S' THEN N'server-derived' ELSE N'device-reported' END
                + ISNULL(N' · reasons ' + g.ReasonCodes, N'') + ISNULL(N' · cause ' + g.Cause, N'')
                + ISNULL(N' · ' + CONVERT(NVARCHAR(20), g.Latitude) + N',' + CONVERT(NVARCHAR(20), g.Longitude) + ISNULL(N' ±' + CONVERT(NVARCHAR(20), g.Accuracy) + N' m', N''), N'') AS NVARCHAR(2000)),
           g.EmployeeID, g.DeviceID, NULL, CAST(0 AS BIT)
    FROM dbo.AppGPSIntegrityEvent AS g WHERE g.ServerReceivedUtc >= @from AND g.ServerReceivedUtc < @to AND {F("g.EmployeeID", "g.DeviceID")}
    UNION ALL
    SELECT d.ServerReceivedUtc, d.DeviceTimeUtc, 'Device', CAST(d.EventType AS NVARCHAR(200)), d.Severity, NULL,
           CAST(N'indicator only · ' + ISNULL(d.Details, N'') AS NVARCHAR(2000)), d.EmployeeID, d.DeviceID, NULL, CAST(0 AS BIT)
    FROM dbo.AppDeviceSecurityEvent AS d WHERE d.ServerReceivedUtc >= @from AND d.ServerReceivedUtc < @to AND {F("d.EmployeeID", "d.DeviceID")}
    UNION ALL
    SELECT al.FirstSeenUtc, NULL, 'Alert', CAST(CAST(al.AlertType AS NVARCHAR(5)) AS NVARCHAR(200)), al.Severity,
           CAST(CASE al.Status WHEN 1 THEN N'Open' WHEN 2 THEN N'Acknowledged' WHEN 3 THEN N'Resolved' ELSE N'Dismissed' END AS NVARCHAR(20)),
           CAST(al.Title + ISNULL(N': ' + al.Message, N'') + ISNULL(N' · ' + al.Details, N'') + N' · x' + CAST(al.OccurrenceCount AS NVARCHAR(10)) AS NVARCHAR(2000)),
           al.EmployeeID, al.DeviceID, NULL, CAST(0 AS BIT)
    FROM dbo.AppAlert AS al WHERE al.FirstSeenUtc >= @from AND al.FirstSeenUtc < @to AND {F("al.EmployeeID", "al.DeviceID")}
) AS x
LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = x.EmployeeID
WHERE (@source IS NULL OR x.Source = @source) AND (@sev IS NULL OR x.Severity >= @sev)
ORDER BY x.ServerUtc DESC", Params(caller, f, fromUtc, toUtc, Math.Clamp(take, 1, 5000)), cancellationToken: ct, commandTimeout: 120))).ToList();
    }

    public async Task<IReadOnlyList<SecurityAlertDto>> AlertsAsync(int? employeeId, CancellationToken ct) =>
        await deviceSecurity.AlertsAsync(await actor.GetAsync(ct), true, employeeId, 100, ct);

    public async Task<SecurityAlertDto> ResolveAsync(long alertId, AlertStatus to, string? remarks, CancellationToken ct) =>
        await deviceSecurity.ResolveAlertAsync(await actor.GetAsync(ct), alertId, new ResolveAlertRequest { ToStatus = to, Remarks = remarks ?? "" }, ct);

    /// <summary>Every view of the dashboard or an investigation is audited (design §10).</summary>
    public async Task AuditViewAsync(string action, int? employeeId, SecurityFilter f, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        await events.WriteAsync(AuditEventEntry.For(caller, AuditModules.Security, action, employeeId is null ? "SecurityDashboard" : "Employee",
            employeeId?.ToString(CultureInfo.InvariantCulture), AuditEventCategory.Security, severity: employeeId is null ? AuditEventSeverity.Info : AuditEventSeverity.Warning) with
        {
            Metadata = new { fromUtc, toUtc, f.EmployeeId, f.DeviceId, f.DepartmentId, f.EventType, f.Severity, channel = "portal", userAgent = caller.UserAgent }
        }, ct);
        if (employeeId is not null)
            await accessLog.LogAsync("SecurityInvestigation", employeeId, "Employee", employeeId.Value.ToString(CultureInfo.InvariantCulture),
                $"{fromUtc:yyyy-MM-dd HH:mm}..{toUtc:yyyy-MM-dd HH:mm} UTC", ct);
    }

    public async Task<bool> CanSeeAsync(int employeeId, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        return await ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, employeeId, ct)
               && await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct)) > 0;
    }

    /// <summary>usp_AppAuditEvent_Verify over the whole live chain (audit.view). The verification itself is audited afterwards.</summary>
    public async Task<ChainVerifyResult> VerifyChainAsync(CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (!caller.Has(Permissions.AuditView)) throw new ReviewException("Permission audit.view is required.");
        ChainVerifyResult r;
        using (var cn = await db.OpenAsync(ct))
            r = await cn.QuerySingleAsync<ChainVerifyResult>(new CommandDefinition("dbo.usp_AppAuditEvent_Verify", new { FromID = (long?)null, ToID = (long?)null },
                commandType: CommandType.StoredProcedure, cancellationToken: ct, commandTimeout: 600));
        await events.WriteAsync(AuditEventEntry.For(caller, AuditModules.Security, "AuditEventChainVerified", "AppAuditEvent", null, AuditEventCategory.Security,
            r.IsValid ? AuditEventResult.Success : AuditEventResult.Failure, r.IsValid ? AuditEventSeverity.Info : AuditEventSeverity.Critical) with
        {
            NewValue = new { r.IsValid, r.RowsChecked, r.FirstBrokenAuditEventID, r.Problem, r.HeadAuditEventID, headRowHash = r.HeadHex, r.HeadMatches }
        }, ct);
        return r;
    }
}
