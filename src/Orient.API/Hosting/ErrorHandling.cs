using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;

namespace Orient.API.Hosting;

/// <summary>Builds RFC 7807 ProblemDetails with extensions.code = ErrorCodes.* and the correlation id. Never includes stack traces.</summary>
public static class Problems
{
    public static ProblemDetails Create(HttpContext ctx, int status, string code, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null, IReadOnlyDictionary<string, object?>? extensions = null)
    {
        var pd = errors is null ? new ProblemDetails() : new ValidationProblemDetails(errors.ToDictionary(k => k.Key, v => v.Value));
        pd.Status = status;
        pd.Title = title;
        pd.Detail = detail;
        pd.Type = $"https://httpstatuses.io/{status}";
        pd.Instance = ctx.Request.Path;
        pd.Extensions["code"] = code;
        pd.Extensions["correlationId"] = ctx.TraceIdentifier;
        if (extensions is not null) foreach (var kv in extensions) pd.Extensions[kv.Key] = kv.Value;
        return pd;
    }

    public static Task WriteAsync(HttpContext ctx, int status, string code, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null, IReadOnlyDictionary<string, object?>? extensions = null)
    {
        if (ctx.Response.HasStarted) return Task.CompletedTask;
        ctx.Response.StatusCode = status;
        var pd = Create(ctx, status, code, title, detail, errors, extensions);
        return ctx.Response.WriteAsJsonAsync<object>(pd, ApiJson.Options, "application/problem+json");
    }

    public static string TitleFor(int status) => status switch
    {
        400 => "Bad request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not found", 409 => "Conflict", 413 => "Payload too large",
        422 => "Unprocessable entity", 423 => "Locked", 429 => "Too many requests", 503 => "Service unavailable", _ => "Server error"
    };
}

/// <summary>
/// Global exception mapping: OrientApiException → its status/code; SQL unavailable/transient → 503 DATABASE_UNAVAILABLE + Retry-After;
/// malformed request bodies → 400; everything else → 500 SERVER_ERROR (details only in the server log).
/// </summary>
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case OrientApiException api:
                if (api.Status >= 500) logger.LogWarning("{Code}: {Message}", api.Code, api.Message);
                await Problems.WriteAsync(ctx, api.Status, api.Code, Problems.TitleFor(api.Status), api.Message, api.Errors, api.Extensions);
                return true;
            case BadHttpRequestException bad:
                var code = bad.StatusCode == 413 ? ErrorCodes.EvidenceTooLarge : ErrorCodes.ValidationFailed;
                await Problems.WriteAsync(ctx, bad.StatusCode, code, Problems.TitleFor(bad.StatusCode), bad.StatusCode == 413 ? "The request body is too large." : "The request could not be read.");
                return true;
            case JsonException:
                await Problems.WriteAsync(ctx, 400, ErrorCodes.ValidationFailed, "Bad request", "The request body is not valid JSON for this endpoint.");
                return true;
            case OperationCanceledException when ctx.RequestAborted.IsCancellationRequested:
                ctx.Response.StatusCode = 499;
                return true;
        }

        if (DbAvailability.IsUnavailable(ex))
        {
            logger.LogWarning(ex, "Database unavailable while handling {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
            ctx.Response.Headers.RetryAfter = "30";
            await Problems.WriteAsync(ctx, 503, ErrorCodes.DatabaseUnavailable, "Service unavailable",
                "The database is temporarily unavailable. Your data is safe on the device; it will be sent again automatically.");
            return true;
        }
        if (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            logger.LogWarning(ex, "Unique violation not handled by the service");
            await Problems.WriteAsync(ctx, 409, ErrorCodes.Conflict, "Conflict", "The record already exists.");
            return true;
        }

        logger.LogError(ex, "Unhandled exception for {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
        await Problems.WriteAsync(ctx, 500, ErrorCodes.ServerError, "Server error", "An unexpected error occurred. Quote the correlation id when reporting it.");
        return true;
    }
}

/// <summary>JSON: camelCase, enums as numbers, DateTime always written as UTC ('Z'); unspecified incoming times are treated as UTC.</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        if (!o.Converters.OfType<UtcDateTimeConverter>().Any()) o.Converters.Add(new UtcDateTimeConverter());
        return o;
    }
}

public sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetDateTimeOffset(out _) && !reader.TryGetDateTime(out _))
            throw new JsonException("Expected an ISO-8601 date/time string.");
        if (reader.TryGetDateTime(out var dt))
        {
            return dt.Kind switch
            {
                DateTimeKind.Utc => dt,
                DateTimeKind.Local => dt.ToUniversalTime(),
                _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            };
        }
        return reader.GetDateTimeOffset().UtcDateTime;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        writer.WriteStringValue(utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }
}
