using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;

namespace Orient.Infrastructure.Core;

public sealed class SqlConnectionFactory : IDbConnectionFactory
{
    private readonly DatabaseOptions _options;

    public SqlConnectionFactory(IOptions<DatabaseOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
            throw new InvalidOperationException("Database:ConnectionString is not configured.");
    }

    public async Task<IDbConnection> OpenAsync(CancellationToken ct = default)
    {
        var cn = new SqlConnection(_options.ConnectionString);
        try
        {
            await cn.OpenAsync(ct).ConfigureAwait(false);
            return cn;
        }
        catch
        {
            await cn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Thrown/translated when SQL Server is unreachable so the API can answer 503 (client keeps data and retries).</summary>
public sealed class DatabaseUnavailableException(string message, Exception inner) : Exception(message, inner);

public static class SqlErrorClassifier
{
    // Network / availability errors on which the caller should retry later.
    private static readonly HashSet<int> Transient = new() { -2, 2, 53, 64, 233, 4060, 10053, 10054, 10060, 10061, 11001, 40143, 40613, 1205 };

    public static bool IsTransient(Exception ex) =>
        ex is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => Transient.Contains(e.Number))
        || ex is TimeoutException
        || ex.InnerException is not null && IsTransient(ex.InnerException);

    public static bool IsUniqueViolation(Exception ex) =>
        ex is SqlException sql && (sql.Number == 2601 || sql.Number == 2627);
}

public sealed class SystemClock : IClock
{
    private readonly TimeZoneInfo _zone;

    public SystemClock(string? timeZoneId = null)
    {
        _zone = TryFind(timeZoneId) ?? TryFind("India Standard Time") ?? TryFind("Asia/Kolkata") ?? TimeZoneInfo.Utc;
    }

    public DateTime UtcNow => DateTime.UtcNow;

    public DateTime ToLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _zone);

    private static TimeZoneInfo? TryFind(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { return null; }
    }
}
