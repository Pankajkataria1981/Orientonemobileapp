using System.Data;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;

namespace Orient.Infrastructure.Core;

/// <summary>
/// Calls dbo.usp_AppAuditLog_Insert which appends to the SHA-256 hash chain inside a serializable transaction.
/// Audit failures are logged loudly but never swallow the business result silently: callers that require
/// audit-or-fail semantics should use <see cref="WriteAsync(AuditEntry, IDbConnection, IDbTransaction, CancellationToken)"/>.
/// </summary>
public sealed class SqlAuditWriter(IDbConnectionFactory factory, ILogger<SqlAuditWriter> logger) : IAuditWriter
{
    public async Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        try
        {
            using var cn = await factory.OpenAsync(ct).ConfigureAwait(false);
            await WriteAsync(entry, cn, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AUDIT WRITE FAILED {Action} {EntityType} {EntityId} by {Actor}", entry.Action, entry.EntityType, entry.EntityId, entry.ActorEmployeeId);
            throw;
        }
    }

    public static Task WriteAsync(AuditEntry entry, IDbConnection cn, IDbTransaction? tx, CancellationToken ct = default) =>
        cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAuditLog_Insert", new
        {
            entry.ActorEmployeeId,
            entry.ActorType,
            entry.Action,
            entry.EntityType,
            entry.EntityId,
            entry.OldValues,
            entry.NewValues,
            entry.IpAddress,
            entry.CorrelationId
        }, tx, commandType: CommandType.StoredProcedure, cancellationToken: ct));
}
