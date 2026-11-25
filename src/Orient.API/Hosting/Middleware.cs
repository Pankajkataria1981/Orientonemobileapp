using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Infrastructure;
using Orient.Infrastructure.Ai;
using Orient.Infrastructure.Data;

namespace Orient.API.Hosting;

/// <summary>X-Correlation-Id: accepted from the client when well-formed, else generated; echoed in the response, logs and ProblemDetails.</summary>
public sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public const string Header = "X-Correlation-Id";

    [GeneratedRegex("^[A-Za-z0-9._:-]{8,64}$")]
    private static partial Regex Valid();

    public async Task InvokeAsync(HttpContext ctx)
    {
        var id = ctx.Request.Headers[Header].ToString();
        if (!Valid().IsMatch(id)) id = Guid.NewGuid().ToString("N");
        ctx.TraceIdentifier = id;
        ctx.Response.Headers[Header] = id;
        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
            await next(ctx);
    }
}

/// <summary>Marks mobile upload endpoints whose every call is recorded in AppSyncAudit (device vs server clock, counts, status, duration).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SyncAuditAttribute(string endpoint) : Attribute
{
    public string Endpoint { get; } = endpoint;
}

public sealed record SyncCounts(int Received, int Accepted, int Duplicate, int Rejected);

public static class SyncAuditItems
{
    public static void SetSyncCounts(this HttpContext ctx, int received, int accepted, int duplicate, int rejected) =>
        ctx.Items[typeof(SyncCounts)] = new SyncCounts(received, accepted, duplicate, rejected);
}

public sealed class SyncAuditMiddleware(RequestDelegate next, ILogger<SyncAuditMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext ctx, IDbConnectionFactory factory)
    {
        var meta = ctx.GetEndpoint()?.Metadata.GetMetadata<SyncAuditAttribute>();
        if (meta is null || ctx.User.Identity?.IsAuthenticated != true) { await next(ctx); return; }
        var sw = Stopwatch.StartNew();
        int? status = null;
        string? errorCode = null;
        try
        {
            await next(ctx);
            status = ctx.Response.StatusCode;
        }
        catch (Exception ex)
        {
            (status, errorCode) = ex switch
            {
                OrientApiException api => (api.Status, api.Code),
                _ when DbAvailability.IsUnavailable(ex) => (503, ErrorCodes.DatabaseUnavailable),
                _ => (500, ErrorCodes.ServerError)
            };
            throw;
        }
        finally
        {
            if (status != 503) // when SQL is down there is nowhere to write the audit row
            {
                try
                {
                    var caller = ctx.Caller();
                    var counts = ctx.Items.TryGetValue(typeof(SyncCounts), out var c) && c is SyncCounts sc ? sc : new SyncCounts(1, status < 400 ? 1 : 0, 0, status >= 400 ? 1 : 0);
                    var now = DateTime.UtcNow;
                    using var cn = await factory.OpenAsync(CancellationToken.None);
                    await OpsWriter.SyncAuditAsync(cn, new OpsWriter.SyncAuditEntry(caller.EmployeeId, caller.DeviceId, meta.Endpoint, ctx.TraceIdentifier, caller.DeviceClockUtc,
                        caller.DeviceClockUtc is { } d ? (int)Math.Clamp((d - now).TotalSeconds, int.MinValue, int.MaxValue) : null,
                        counts.Received, counts.Accepted, counts.Duplicate, counts.Rejected, status ?? 500, errorCode, null, (int)sw.ElapsedMilliseconds,
                        ctx.Request.ContentLength is { } len ? (int)Math.Min(len, int.MaxValue) : null, caller.AppVersion));
                }
                catch (Exception ex) { logger.LogWarning(ex, "Could not write AppSyncAudit for {Endpoint}", meta.Endpoint); }
            }
        }
    }
}

// ------------------------------------------------------------------ Health checks
public sealed class DatabaseHealthCheck(IDbConnectionFactory factory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var cn = await factory.OpenAsync(timeout.Token);
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.CommandTimeout = 5;
            cmd.ExecuteScalar();
            return HealthCheckResult.Healthy("SQL Server reachable");
        }
        catch (Exception ex) { return HealthCheckResult.Unhealthy("SQL Server unreachable", ex); }
    }
}

public sealed class EvidenceStoreHealthCheck(IOptions<EvidenceStorageOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var root = options.Value.RootPath;
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, ".health-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            File.Delete(probe);
            return Task.FromResult(HealthCheckResult.Healthy("Evidence store writable"));
        }
        catch (Exception ex) { return Task.FromResult(HealthCheckResult.Unhealthy("Evidence store not writable", ex)); }
    }
}

/// <summary>Ollama outage only degrades the service (verification waits/finalises without server OCR); it never fails health.</summary>
public sealed class OllamaHealthCheck(IVisionOcrClient ocr, IOptions<OllamaOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (!options.Value.Enabled) return HealthCheckResult.Healthy("Server OCR disabled by configuration");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await ocr.IsAvailableAsync(timeout.Token) ? HealthCheckResult.Healthy("Ollama reachable") : HealthCheckResult.Degraded("Ollama unreachable");
        }
        catch (OperationCanceledException) { return HealthCheckResult.Degraded("Ollama timed out"); }
    }
}
