using System.Collections;
using System.Globalization;
using Orient.Application.Common;

namespace Orient.Admin.Infrastructure;

/// <summary>Turns errors of the shared enterprise services (OrientApiException) into readable portal messages.</summary>
public static class ApiErrors
{
    public static string Describe(this OrientApiException ex)
    {
        var parts = new List<string> { ex.Message };
        if (ex.Errors is { Count: > 0 } errors)
            foreach (var (field, messages) in errors)
                foreach (var m in messages)
                    if (!string.Equals(m, ex.Message, StringComparison.Ordinal)) parts.Add($"{field}: {m}");
        if (ex.Extensions is { Count: > 0 } ext)
            foreach (var (key, value) in ext)
            {
                var text = value switch
                {
                    null => null,
                    string s => s,
                    IEnumerable e => string.Join(", ", e.Cast<object?>().Select(o => Convert.ToString(o, CultureInfo.InvariantCulture))),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture)
                };
                if (!string.IsNullOrEmpty(text)) parts.Add(key switch
                {
                    "notGrantable" => "Not grantable by you: " + text,
                    "outsideScope" => "Outside your scope: " + text,
                    "accessVersion" => "Current access version: " + text,
                    _ => key + ": " + text
                });
            }
        return string.Join(" ", parts);
    }

    /// <summary>HTTP status for a controller result (403 / 404 / 409 / 400).</summary>
    public static int StatusOf(OrientApiException ex) => ex.Status;
}
