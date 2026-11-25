using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Orient.Application.Abstractions;
using Orient.Domain;
using Orient.Infrastructure.Core;

namespace Orient.Infrastructure.Data;

/// <summary>Small helpers for Dapper parameters and SQL type conversions (DECIMAL(9,6) coordinates etc.).</summary>
public static class Db
{
    /// <summary>VARCHAR/CHAR parameter (avoids NVARCHAR→VARCHAR implicit conversions that defeat index seeks).</summary>
    public static DbString Ansi(string? value, int length, bool fixedLength = false) =>
        new() { Value = value, IsAnsi = true, Length = length, IsFixedLength = fixedLength };

    public static decimal? Coord(double? v) => v is null ? null : Math.Round((decimal)v.Value, 6);
    public static decimal? Measure(double? v, decimal max = 999_999.99m)
    {
        if (v is null || double.IsNaN(v.Value) || double.IsInfinity(v.Value)) return null;
        var d = Math.Round((decimal)v.Value, 2);
        return d > max ? max : d < -max ? -max : d;
    }
    public static decimal? Score(double? v) => v is null ? null : Math.Round((decimal)Math.Clamp(v.Value, 0, 1), 4);
    public static byte? Battery(int? v) => v is >= 0 and <= 100 ? (byte)v.Value : null;

    public static DateTime Utc(DateTime v) => DateTime.SpecifyKind(v, DateTimeKind.Utc);
    public static DateTime? Utc(DateTime? v) => v is null ? null : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc);

    public static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    /// <summary>Single row into a value tuple, or null when there is no row (Dapper does not map Nullable&lt;ValueTuple&gt;).</summary>
    public static async Task<T?> RowOrNullAsync<T>(this IDbConnection cn, CommandDefinition cmd) where T : struct
    {
        foreach (var row in await cn.QueryAsync<T>(cmd)) return row;
        return null;
    }

    public static async Task<T> InTransactionAsync<T>(IDbConnectionFactory factory, Func<IDbConnection, IDbTransaction, Task<T>> work, CancellationToken ct,
        IsolationLevel level = IsolationLevel.ReadCommitted)
    {
        using var cn = await factory.OpenAsync(ct).ConfigureAwait(false);
        using var tx = cn.BeginTransaction(level);
        try
        {
            var result = await work(cn, tx).ConfigureAwait(false);
            tx.Commit();
            return result;
        }
        catch
        {
            try { tx.Rollback(); } catch { /* connection may be broken */ }
            throw;
        }
    }
}

/// <summary>Classifies database failures that mean "SQL Server is unavailable — retry later" (API answers 503).</summary>
public static class DbAvailability
{
    // In addition to SqlErrorClassifier: database offline / not accessible / login-time DB open failures / resource errors.
    private static readonly HashSet<int> Extra = new() { 942, 945, 976, 978, 983, 4060, 4221, 40197, 40501, 49918, 49919, 49920, 1222 };

    public static bool IsUnavailable(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is DatabaseUnavailableException) return true;
            if (SqlErrorClassifier.IsTransient(e)) return true;
            if (e is SqlException sql && (sql.Class >= 20 || sql.Errors.Cast<SqlError>().Any(x => Extra.Contains(x.Number)))) return true;
            if (e is InvalidOperationException ioe && ioe.Message.Contains("obtaining a connection from the pool", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// <summary>Local business dates (TimeZoneId, default IST) from UTC and back.</summary>
public static class BusinessTime
{
    public static DateTime LocalDate(this IClock clock, DateTime utc) => clock.ToLocal(utc).Date;
    public static DateTime TodayLocal(this IClock clock) => clock.ToLocal(clock.UtcNow).Date;

    /// <summary>Converts a local wall-clock time to UTC using the zone offset at that instant (exact for IST, which has no DST).</summary>
    public static DateTime LocalToUtc(this IClock clock, DateTime local)
    {
        var probe = DateTime.SpecifyKind(local, DateTimeKind.Utc);
        var offset = clock.ToLocal(probe) - probe;
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    public static TimeSpan ParseTime(string? hhmm, TimeSpan fallback) =>
        TimeSpan.TryParseExact(hhmm?.Trim(), @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : fallback;
}

/// <summary>Writes operational side records (timeline, alerts, notifications, sync audit, security events, data-access log).</summary>
public static class OpsWriter
{
    public static Task TimelineAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, ActivityType type, DateTime occurredUtc, DateTime dateLocal,
        string summary, Guid? deviceId = null, double? lat = null, double? lon = null, OwnerType? refType = null, Guid? refId = null,
        VerificationStatus? status = null, int? evidenceCount = null, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppActivityTimeline_Add", new
        {
            EmployeeID = employeeId, ActivityType = (short)type, OccurredUtc = occurredUtc, ActivityDateLocal = dateLocal.Date,
            Summary = Db.Truncate(summary, 500), DeviceID = deviceId, Latitude = Db.Coord(lat), Longitude = Db.Coord(lon),
            ReferenceType = refType is null ? (byte?)null : (byte)refType.Value, ReferenceID = refId,
            VerificationStatus = status is null ? (byte?)null : (byte)status.Value, EvidenceCount = evidenceCount
        }, tx, commandType: CommandType.StoredProcedure, cancellationToken: ct));

    public sealed record AlertResult(long AlertID, bool IsNew, int OccurrenceCount, byte Status);

    public static Task<AlertResult> RaiseAlertAsync(IDbConnection cn, IDbTransaction? tx, AlertType type, AlertSeverity severity, string dedupKey, string title,
        string? message = null, int? employeeId = null, Guid? deviceId = null, int? departmentId = null, OwnerType? refType = null, Guid? refId = null,
        double? lat = null, double? lon = null, string? details = null, DateTime? occurredUtc = null, CancellationToken ct = default) =>
        cn.QuerySingleAsync<AlertResult>(new CommandDefinition("dbo.usp_AppAlert_Raise", new
        {
            AlertType = (short)type, Severity = (byte)severity, DedupKey = Db.Truncate(dedupKey, 200), Title = Db.Truncate(title, 200),
            Message = Db.Truncate(message, 2000), EmployeeID = employeeId, DeviceID = deviceId, DepartmentID = departmentId,
            ReferenceType = refType is null ? (byte?)null : (byte)refType.Value, ReferenceID = refId,
            Latitude = Db.Coord(lat), Longitude = Db.Coord(lon), Details = Db.Truncate(details, 4000), OccurredUtc = occurredUtc
        }, tx, commandType: CommandType.StoredProcedure, cancellationToken: ct));

    public static Task NotifyAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, string title, string body, string? category,
        OwnerType? refType = null, Guid? refId = null, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppNotification (EmployeeID, Title, Body, Category, ReferenceType, ReferenceID)
            VALUES (@employeeId, @title, @body, @category, @refType, @refId)
            """, new { employeeId, title = Db.Truncate(title, 200), body = Db.Truncate(body, 2000), category = Db.Ansi(category, 30),
                       refType = refType is null ? (byte?)null : (byte)refType.Value, refId }, tx, cancellationToken: ct));

    public static Task SecurityEventAsync(IDbConnection cn, IDbTransaction? tx, string eventType, AlertSeverity severity, int? employeeId, Guid? deviceId,
        string? ip, string? correlationId, string? details, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppSecurityEvent (EventType, Severity, EmployeeID, DeviceID, IpAddress, CorrelationId, Details)
            VALUES (@eventType, @severity, @employeeId, @deviceId, @ip, @correlationId, @details)
            """, new { eventType = Db.Ansi(eventType, 50), severity = (byte)severity, employeeId, deviceId, ip = Db.Ansi(Db.Truncate(ip, 45), 45),
                       correlationId = Db.Ansi(Db.Truncate(correlationId, 100), 100), details = Db.Truncate(details, 2000) }, tx, cancellationToken: ct));

    public static Task DataAccessAsync(IDbConnection cn, int viewerId, int? subjectId, string accessType, string? entityType, string? entityId, string? ip,
        string? details, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppDataAccessLog (ViewerEmployeeID, SubjectEmployeeID, AccessType, EntityType, EntityID, IpAddress, Details)
            VALUES (@viewerId, @subjectId, @accessType, @entityType, @entityId, @ip, @details)
            """, new { viewerId, subjectId, accessType = Db.Ansi(accessType, 40), entityType = Db.Ansi(entityType, 50), entityId = Db.Truncate(entityId, 100),
                       ip = Db.Ansi(Db.Truncate(ip, 45), 45), details = Db.Truncate(details, 1000) }, cancellationToken: ct));

    public sealed record SyncAuditEntry(int? EmployeeId, Guid? DeviceId, string Endpoint, string? CorrelationId, DateTime? DeviceClockUtc, int? ClockSkewSeconds,
        int ItemsReceived, int ItemsAccepted, int ItemsDuplicate, int ItemsRejected, int HttpStatus, string? ErrorCode, string? ErrorMessage,
        int? DurationMs, int? PayloadBytes, string? AppVersion);

    public static Task SyncAuditAsync(IDbConnection cn, SyncAuditEntry e, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppSyncAudit (EmployeeID, DeviceID, Endpoint, CorrelationId, DeviceClockUtc, ClockSkewSeconds, ItemsReceived, ItemsAccepted,
                                     ItemsDuplicate, ItemsRejected, HttpStatus, ErrorCode, ErrorMessage, DurationMs, PayloadBytes, AppVersion)
            VALUES (@EmployeeId, @DeviceId, @Endpoint, @CorrelationId, @DeviceClockUtc, @ClockSkewSeconds, @ItemsReceived, @ItemsAccepted,
                    @ItemsDuplicate, @ItemsRejected, @HttpStatus, @ErrorCode, @ErrorMessage, @DurationMs, @PayloadBytes, @AppVersion)
            """, new
            {
                e.EmployeeId, e.DeviceId, Endpoint = Db.Ansi(Db.Truncate(e.Endpoint, 100), 100), CorrelationId = Db.Ansi(Db.Truncate(e.CorrelationId, 100), 100),
                e.DeviceClockUtc, e.ClockSkewSeconds, e.ItemsReceived, e.ItemsAccepted, e.ItemsDuplicate, e.ItemsRejected, HttpStatus = (short)e.HttpStatus,
                ErrorCode = Db.Ansi(Db.Truncate(e.ErrorCode, 50), 50), ErrorMessage = Db.Truncate(e.ErrorMessage, 1000), e.DurationMs, e.PayloadBytes,
                AppVersion = Db.Truncate(e.AppVersion, 30)
            }, cancellationToken: ct));
}
