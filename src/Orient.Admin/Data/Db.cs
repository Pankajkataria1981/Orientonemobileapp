using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Core;
using Orient.Domain;

namespace Orient.Admin.Data;

/// <summary>Thin wrapper around the shared <see cref="IDbConnectionFactory"/> with transaction support.</summary>
public sealed class Db(IDbConnectionFactory factory)
{
    public Task<IDbConnection> OpenAsync(CancellationToken ct = default) => factory.OpenAsync(ct);

    public async Task<T> InTransactionAsync<T>(Func<IDbConnection, IDbTransaction, Task<T>> work, CancellationToken ct = default)
    {
        using var cn = await factory.OpenAsync(ct);
        using var tx = cn.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            var result = await work(cn, tx);
            tx.Commit();
            return result;
        }
        catch
        {
            try { tx.Rollback(); } catch { /* connection already broken */ }
            throw;
        }
    }

    public Task InTransactionAsync(Func<IDbConnection, IDbTransaction, Task> work, CancellationToken ct = default) =>
        InTransactionAsync<int>(async (cn, tx) => { await work(cn, tx); return 0; }, ct);
}

/// <summary>
/// Audit writer for portal mutations. Audit is mandatory: entries are written through the shared
/// <see cref="SqlAuditWriter"/> (usp_AppAuditLog_Insert, hash chain) inside the same transaction as the
/// change, so a change without its audit row can never be committed. Design §2: every entry is ALSO written to the central,
/// tamper-evident AppAuditEvent (category Admin, redacted by AuditRedactor) through <see cref="IAuditEventWriter"/> in the same
/// transaction.
/// </summary>
public sealed class PortalAudit(ICurrentUser user, IAuditWriter writer, IAuditEventWriter? events = null)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string? Serialize(object? value) => value switch
    {
        null => null,
        string s => s,
        _ => JsonSerializer.Serialize(value, Json)
    };

    public AuditEntry Entry(string action, string entityType, object? entityId, object? oldValues = null, object? newValues = null, int? actorOverride = null) =>
        new(action, entityType, entityId?.ToString(), actorOverride ?? (user.IsAuthenticated ? user.EmployeeId : null), "Admin",
            Serialize(oldValues), Serialize(newValues), user.IpAddress, "portal:" + Guid.NewGuid().ToString("N")[..12]);

    /// <summary>Module name for AppAuditEvent derived from the audited entity.</summary>
    public static string ModuleFor(string entityType, string action)
    {
        var e = entityType ?? "";
        if (e.StartsWith("AppLeave", StringComparison.Ordinal) || e.StartsWith("AppHoliday", StringComparison.Ordinal)) return AuditModules.Leave;
        if (e.StartsWith("AppSalarySlip", StringComparison.Ordinal) || action.StartsWith("SalarySlip", StringComparison.Ordinal)) return AuditModules.SalarySlip;
        if (e.StartsWith("AppBroadcast", StringComparison.Ordinal)) return AuditModules.Broadcast;
        if (e is "AppSettings") return AuditModules.Settings;
        if (e is "AppRole" or "AppUserRole" or "AppUnit" or "AppUserPermissionOverride") return AuditModules.Access;
        if (e is "AppAlert" or "AppAuditLog" or "AppAuditEvent") return AuditModules.Security;
        if (e is "AppEmployee" or "AppUserCredential" or "AppPasswordResetRequest")
            return action.StartsWith("Portal", StringComparison.Ordinal) || action.StartsWith("Password", StringComparison.Ordinal) ? AuditModules.Auth : "Users";
        if (e is "AppDeviceRegistration") return AuditModules.Device;
        return "Portal";
    }

    private AuditEventEntry EventFor(AuditEntry a) => new()
    {
        Module = ModuleFor(a.EntityType, a.Action), Action = a.Action, EntityType = a.EntityType, EntityId = a.EntityId,
        Category = AuditEventCategory.Admin, Result = AuditEventResult.Success, Severity = AuditEventSeverity.Info,
        EmployeeId = a.ActorEmployeeId, EmployeeCode = user.IsAuthenticated && a.ActorEmployeeId == user.EmployeeId && user.EmployeeCode.Length > 0 ? user.EmployeeCode : null,
        OldValueJson = a.OldValues, NewValueJson = a.NewValues, IpAddress = a.IpAddress, CorrelationId = a.CorrelationId,
        Metadata = new { channel = "portal", userAgent = user.UserAgent }
    };

    /// <summary>Writes the audit rows (AppAuditLog + AppAuditEvent) inside the caller's transaction.</summary>
    public async Task WriteAsync(IDbConnection cn, IDbTransaction tx, string action, string entityType, object? entityId,
        object? oldValues = null, object? newValues = null, CancellationToken ct = default)
    {
        var entry = Entry(action, entityType, entityId, oldValues, newValues);
        await SqlAuditWriter.WriteAsync(entry, cn, tx, ct);
        if (events is not null) await events.WriteAsync(EventFor(entry), cn, tx, ct);
    }

    /// <summary>Standalone audit (no business transaction), e.g. login/logout/export.</summary>
    public async Task WriteAsync(string action, string entityType, object? entityId, object? oldValues = null, object? newValues = null,
        CancellationToken ct = default, int? actorOverride = null)
    {
        var entry = Entry(action, entityType, entityId, oldValues, newValues, actorOverride);
        await writer.WriteAsync(entry, ct);
        if (events is not null) await events.WriteAsync(EventFor(entry), ct);
    }
}

/// <summary>Writes AppDataAccessLog rows (who viewed whose location / route / evidence / export).</summary>
public sealed class DataAccessLogger(Db db, ICurrentUser user, ILogger<DataAccessLogger> logger)
{
    public async Task LogAsync(string accessType, int? subjectEmployeeId, string? entityType = null, string? entityId = null,
        string? details = null, CancellationToken ct = default)
    {
        try
        {
            using var cn = await db.OpenAsync(ct);
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppDataAccessLog (ViewerEmployeeID, SubjectEmployeeID, AccessType, EntityType, EntityID, IpAddress, Details)
VALUES (@viewer, @subject, @accessType, @entityType, @entityId, @ip, @details);",
                new
                {
                    viewer = user.EmployeeId, subject = subjectEmployeeId, accessType, entityType, entityId,
                    ip = user.IpAddress, details = details is { Length: > 1000 } ? details[..1000] : details
                }, cancellationToken: ct));
        }
        catch (Exception ex)
        {
            // Viewing must not silently skip the log: surface as an error (the request fails).
            logger.LogError(ex, "Data access log write failed ({AccessType}, subject {Subject})", accessType, subjectEmployeeId);
            throw;
        }
    }
}
