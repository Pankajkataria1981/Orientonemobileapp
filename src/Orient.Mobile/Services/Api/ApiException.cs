using System.Net;

namespace Orient.Mobile.Services.Api;

public enum ApiErrorKind
{
    Network,
    Timeout,
    Certificate,
    Server,
    DatabaseUnavailable,
    RateLimited,
    Validation,
    Unauthorized,
    DeviceRevoked,
    Forbidden,
    NotFound,
    Conflict,
    NotSignedIn
}

/// <summary>A transport-level failure: Unreachable = no HTTP response at all; otherwise the server answered 5xx.</summary>
public sealed record TransportFailure(bool Unreachable, string Diagnostic);

/// <summary>Failure of an API call, classified as transient (retry with backoff) or permanent (keep with error).</summary>
public sealed class ApiException : Exception
{
    public ApiErrorKind Kind { get; }
    public HttpStatusCode? StatusCode { get; }
    /// <summary>ProblemDetails extensions.code (Contracts.ErrorCodes) when present.</summary>
    public string? Code { get; }
    public IReadOnlyDictionary<string, string[]>? ValidationErrors { get; }

    public ApiException(ApiErrorKind kind, string message, HttpStatusCode? status = null, string? code = null,
        IReadOnlyDictionary<string, string[]>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = status;
        Code = code;
        ValidationErrors = errors;
    }

    /// <summary>Network, timeout, 5xx, 503 DATABASE_UNAVAILABLE and 429 are retried automatically.</summary>
    public bool IsTransient => Kind is ApiErrorKind.Network or ApiErrorKind.Timeout or ApiErrorKind.Server
        or ApiErrorKind.DatabaseUnavailable or ApiErrorKind.RateLimited;

    public override string ToString() => $"{Kind} {(int?)StatusCode} {Code}: {Message}";
}
