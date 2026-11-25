using Orient.Contracts;

namespace Orient.Application.Common;

/// <summary>
/// A business/validation failure that the API turns into an RFC 7807 ProblemDetails response with
/// <c>extensions.code</c> = one of <see cref="ErrorCodes"/>. Never carries stack traces or SQL details to the client.
/// </summary>
public sealed class OrientApiException : Exception
{
    public OrientApiException(int status, string code, string message,
        IReadOnlyDictionary<string, string[]>? errors = null,
        IReadOnlyDictionary<string, object?>? extensions = null) : base(message)
    {
        Status = status;
        Code = code;
        Errors = errors;
        Extensions = extensions;
    }

    public int Status { get; }
    public string Code { get; }
    public IReadOnlyDictionary<string, string[]>? Errors { get; }
    public IReadOnlyDictionary<string, object?>? Extensions { get; }

    public static OrientApiException Validation(IReadOnlyDictionary<string, string[]> errors, string message = "One or more fields are invalid.") =>
        new(400, ErrorCodes.ValidationFailed, message, errors);

    public static OrientApiException Validation(string field, string message) =>
        new(400, ErrorCodes.ValidationFailed, message, new Dictionary<string, string[]> { [field] = new[] { message } });

    public static OrientApiException NotFound(string message = "The requested record was not found.") => new(404, ErrorCodes.NotFound, message);
    public static OrientApiException Forbidden(string message = "You are not allowed to access this record.") => new(403, ErrorCodes.Forbidden, message);
    public static OrientApiException Conflict(string message, string code = ErrorCodes.Conflict, IReadOnlyDictionary<string, object?>? ext = null) => new(409, code, message, extensions: ext);
}
