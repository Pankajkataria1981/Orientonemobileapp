using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Orient.Application.Common;
using Orient.Domain;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;

namespace Orient.API.Hosting;

/// <summary>
/// [AuditEvent(module, action, entityRouteKey?)] — every annotated action writes an AppAuditEvent with the outcome:
/// Success, Failure (4xx/5xx other than 403) or Denied (403 from the service; 403 from a permission policy is written by
/// <see cref="ProblemAuthorizationResultHandler"/>). <see cref="OnlyFailures"/> is used where the service itself writes a richer
/// success event (or where AppSyncAudit already records every successful high-volume call).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class AuditEventAttribute(string module, string action, string? entityRouteKey = null) : Attribute
{
    public string Module { get; } = module;
    public string Action { get; } = action;
    public string? EntityRouteKey { get; } = entityRouteKey;
    public string? EntityType { get; set; }
    public bool OnlyFailures { get; set; }
    public string Category { get; set; } = AuditEventCategory.Business;
    public bool Sensitive { get; set; }
}

public sealed class AuditEventFilter(IAuditEventWriter writer) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var meta = context.ActionDescriptor.EndpointMetadata.OfType<AuditEventAttribute>().LastOrDefault();
        if (meta is null) { await next(); return; }
        var executed = await next();
        var http = context.HttpContext;
        int status;
        string? code = null;
        switch (executed.Exception)
        {
            case null:
                status = executed.Result switch
                {
                    IStatusCodeActionResult { StatusCode: { } s } => s,
                    _ => http.Response.StatusCode
                };
                break;
            case OrientApiException api:
                status = api.Status;
                code = api.Code;
                break;
            case OperationCanceledException:
                return;
            default:
                if (DbAvailability.IsUnavailable(executed.Exception)) return; // nowhere to write it
                status = 500;
                code = "SERVER_ERROR";
                break;
        }
        var result = status == 403 ? AuditEventResult.Denied : status >= 400 ? AuditEventResult.Failure : AuditEventResult.Success;
        if (result == AuditEventResult.Success && meta.OnlyFailures) return;

        CallerContext? caller = null;
        if (http.User.Identity?.IsAuthenticated == true)
            try { caller = http.Caller(); } catch (OrientApiException) { /* no usable token */ }
        var entityId = meta.EntityRouteKey is { } key && context.RouteData.Values.TryGetValue(key, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        var severity = result == AuditEventResult.Success ? (meta.Sensitive ? AuditEventSeverity.Warning : AuditEventSeverity.Info)
                     : result == AuditEventResult.Denied ? AuditEventSeverity.Warning : AuditEventSeverity.Info;
        await writer.TryWriteAsync(AuditEventEntry.For(caller, meta.Module, meta.Action, meta.EntityType, entityId, meta.Category, result, severity) with
        {
            IpAddress = http.Connection.RemoteIpAddress?.ToString(), CorrelationId = http.TraceIdentifier,
            Metadata = result == AuditEventResult.Success ? null : new { status, code, method = http.Request.Method, path = http.Request.Path.Value }
        }, CancellationToken.None);
    }
}
