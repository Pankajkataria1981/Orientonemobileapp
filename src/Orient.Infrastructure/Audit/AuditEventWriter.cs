using System.Data;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Audit;

/// <summary>
/// One AppAuditEvent (design §2). Old/new values may be given as objects (serialised camelCase) or as JSON; both are passed
/// through <see cref="AuditRedactor"/> before storage. NEVER put passwords, tokens, PINs, DOB/DOJ, card numbers, salary-slip
/// or medical document contents into any field (the redactor removes known keys, but free text is stored as given).
/// </summary>
public sealed record AuditEventEntry
{
    public Guid? EventUuid { get; init; }
    public int? EmployeeId { get; init; }
    public string? EmployeeCode { get; init; }
    public Guid? DeviceId { get; init; }
    public Guid? SessionId { get; init; }
    public required string Module { get; init; }
    public required string Action { get; init; }
    public string? EntityType { get; init; }
    public string? EntityId { get; init; }
    public string Category { get; init; } = AuditEventCategory.Business;
    public AuditEventSeverity Severity { get; init; } = AuditEventSeverity.Info;
    public string Result { get; init; } = AuditEventResult.Success;
    public object? OldValue { get; init; }
    public object? NewValue { get; init; }
    public string? OldValueJson { get; init; }
    public string? NewValueJson { get; init; }
    public DateTime? DeviceEventTimeUtc { get; init; }
    public string? IpAddress { get; init; }
    public string? ApplicationVersion { get; init; }
    public string? OperatingSystemVersion { get; init; }
    public bool OfflineEventFlag { get; init; }
    public double? GpsLatitude { get; init; }
    public double? GpsLongitude { get; init; }
    public double? GpsAccuracy { get; init; }
    /// <summary>Object (serialised) or JSON string; redacted before storage.</summary>
    public object? Metadata { get; init; }
    public string? CorrelationId { get; init; }

    /// <summary>Entry pre-filled with the actor (employee, device, session, IP, app version, correlation id).</summary>
    public static AuditEventEntry For(CallerContext? actor, string module, string action, string? entityType = null, string? entityId = null,
        string category = AuditEventCategory.Business, string result = AuditEventResult.Success, AuditEventSeverity severity = AuditEventSeverity.Info) => new()
    {
        Module = module, Action = action, EntityType = entityType, EntityId = entityId, Category = category, Result = result, Severity = severity,
        EmployeeId = actor?.EmployeeId, EmployeeCode = string.IsNullOrEmpty(actor?.EmployeeCode) ? null : actor.EmployeeCode,
        DeviceId = actor is null || actor.DeviceId == Guid.Empty ? null : actor.DeviceId,
        SessionId = actor is null || actor.SessionId == Guid.Empty ? null : actor.SessionId,
        IpAddress = actor?.IpAddress, ApplicationVersion = actor?.AppVersion, CorrelationId = actor?.CorrelationId
    };
}

public sealed record AuditEventWriteResult(long AuditEventId, Guid EventUuid, bool Duplicate, DateTime ServerReceivedTimeUtc);

/// <summary>
/// Central audit trail writer (dbo.usp_AppAuditEvent_Insert, tamper-evident hash chain, idempotent per EventUUID).
/// Used by API, Workers and portal. <see cref="WriteAsync(AuditEventEntry, IDbConnection, IDbTransaction?, CancellationToken)"/>
/// joins a caller transaction (audit-or-fail); <see cref="TryWriteAsync"/> never throws (for denied/failure paths).
/// </summary>
public interface IAuditEventWriter
{
    Task<AuditEventWriteResult> WriteAsync(AuditEventEntry entry, CancellationToken ct = default);
    Task<AuditEventWriteResult> WriteAsync(AuditEventEntry entry, IDbConnection cn, IDbTransaction? tx, CancellationToken ct = default);
    Task TryWriteAsync(AuditEventEntry entry, CancellationToken ct = default);
}

public sealed class SqlAuditEventWriter(IDbConnectionFactory factory, ILogger<SqlAuditEventWriter> logger) : IAuditEventWriter
{
    public async Task<AuditEventWriteResult> WriteAsync(AuditEventEntry entry, CancellationToken ct = default)
    {
        using var cn = await factory.OpenAsync(ct);
        return await WriteAsync(entry, cn, null, ct);
    }

    public async Task TryWriteAsync(AuditEventEntry entry, CancellationToken ct = default)
    {
        try { await WriteAsync(entry, CancellationToken.None); }
        catch (Exception ex) { logger.LogError(ex, "AUDIT EVENT WRITE FAILED {Module}/{Action} {Result} employee {EmployeeId}", entry.Module, entry.Action, entry.Result, entry.EmployeeId); }
    }

    public async Task<AuditEventWriteResult> WriteAsync(AuditEventEntry e, IDbConnection cn, IDbTransaction? tx, CancellationToken ct = default)
    {
        var row = await cn.QuerySingleAsync<Row>(new CommandDefinition("dbo.usp_AppAuditEvent_Insert", Parameters(e), tx,
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
        return new AuditEventWriteResult(row.AuditEventID, row.EventUUID, row.Duplicate, Db.Utc(row.ServerReceivedTimeUtc));
    }

    /// <summary>Redacted JSON for an object or JSON string (null stays null).</summary>
    public static string? Json(object? value, string? json)
    {
        if (json is not null) return AuditRedactor.Redact(json);
        if (value is null) return null;
        if (value is string s) return AuditRedactor.Redact(s);
        return AuditRedactor.SerializeAndRedact(value);
    }

    private static object Parameters(AuditEventEntry e) => new
    {
        EventUUID = e.EventUuid, e.EmployeeId, EmployeeCode = Db.Truncate(e.EmployeeCode, 30), DeviceID = e.DeviceId, SessionID = e.SessionId,
        ModuleName = Db.Ansi(Db.Truncate(e.Module, 30), 30), ActionName = Db.Ansi(Db.Truncate(e.Action, 60), 60),
        EntityType = Db.Ansi(Db.Truncate(e.EntityType, 50), 50), EntityID = Db.Truncate(e.EntityId, 100),
        EventCategory = Db.Ansi(AuditEventCategory.IsValid(e.Category) ? e.Category : AuditEventCategory.Business, 20),
        EventSeverity = (byte)Math.Clamp((int)e.Severity, 1, 4),
        EventResult = Db.Ansi(AuditEventResult.IsValid(e.Result) ? e.Result : AuditEventResult.Success, 10),
        OldValueJson = Json(e.OldValue, e.OldValueJson), NewValueJson = Json(e.NewValue, e.NewValueJson),
        DeviceEventTimeUtc = e.DeviceEventTimeUtc, IPAddress = Db.Ansi(Db.Truncate(e.IpAddress, 45), 45),
        ApplicationVersion = Db.Ansi(Db.Truncate(e.ApplicationVersion, 30), 30), OperatingSystemVersion = Db.Ansi(Db.Truncate(e.OperatingSystemVersion, 50), 50),
        e.OfflineEventFlag,
        GpsLatitude = e.GpsLatitude is { } la && la is >= -90 and <= 90 ? Db.Coord(la) : null,
        GpsLongitude = e.GpsLongitude is { } lo && lo is >= -180 and <= 180 ? Db.Coord(lo) : null,
        GpsAccuracy = Db.Measure(e.GpsAccuracy, 9_999_999.99m),
        AdditionalMetadata = Json(e.Metadata, null), CorrelationID = Db.Ansi(Db.Truncate(e.CorrelationId, 100), 100)
    };

    private sealed class Row
    {
        public long AuditEventID { get; set; }
        public Guid EventUUID { get; set; }
        public bool Duplicate { get; set; }
        public DateTime ServerReceivedTimeUtc { get; set; }
    }
}

/// <summary>Module names used in AppAuditEvent.ModuleName (VARCHAR(30)).</summary>
public static class AuditModules
{
    public const string Auth = "Auth";
    public const string Access = "Access";
    public const string Attendance = "Attendance";
    public const string Duty = "Duty";
    public const string Tracking = "Tracking";
    public const string Visit = "Visit";
    public const string Fuel = "Fuel";
    public const string Evidence = "Evidence";
    public const string Leave = "Leave";
    public const string SalarySlip = "SalarySlip";
    public const string Broadcast = "Broadcast";
    public const string Security = "Security";
    public const string Device = "Device";
    public const string Verification = "Verification";
    public const string Sync = "Sync";
    public const string Reports = "Reports";
    public const string Settings = "Settings";
}
