using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orient.Application.Security;

/// <summary>
/// Removes sensitive values (passwords, tokens, secrets, PINs, OTPs, card numbers, DOB/DOJ) from JSON before it is written
/// to the audit trail (design §2 "Never stored"). Works on nested objects and arrays using System.Text.Json only.
/// The key is kept and its value replaced by <see cref="Mask"/> so reviewers can see that the field was present/changed.
/// </summary>
public static partial class AuditRedactor
{
    public const string Mask = "[REDACTED]";

    /// <summary>Stored instead of content that is not valid JSON (it may contain secrets, so it is never stored raw).</summary>
    public const string UnparseableReplacement = "{\"redaction\":\"content was not valid JSON and was not stored\"}";

    // Unambiguous words: matched anywhere in the normalised key (e.g. "newPassword", "refresh_token", "clientSecret").
    private static readonly string[] Substrings = { "password", "passwd", "token", "secret", "dateofbirth", "dateofjoining" };

    // Short words: matched only as a whole word of the key (camelCase / snake_case / kebab-case split), optionally with a
    // plural or a value-like suffix, so that "pin" matches "Pin", "UserPin", "pin_hash" but not "Shipping" or "Mapping".
    private static readonly string[] Words = { "pin", "dob", "doj", "card", "otp" };
    private static readonly string[] WordSuffixes = { "", "s", "no", "num", "number", "hash", "value" };

    private static readonly JsonSerializerOptions DefaultSerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>True when a property name denotes sensitive data (case-insensitive).</summary>
    public static bool IsSensitiveKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var normalised = new string(key.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (Substrings.Any(normalised.Contains)) return true;

        foreach (var token in SplitWords(key))
            foreach (var w in Words)
                if (token.StartsWith(w, StringComparison.Ordinal) && WordSuffixes.Contains(token[w.Length..]))
                    return true;
        return false;
    }

    /// <summary>Redacts a JSON document. Null/blank input is returned unchanged; invalid JSON is replaced.</summary>
    public static string? Redact(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException)
        {
            return UnparseableReplacement;
        }
        if (node is null) return "null";
        RedactNode(node);
        return node.ToJsonString();
    }

    /// <summary>Serialises <paramref name="value"/> (web defaults: camelCase) and redacts the result. Null ⇒ null.</summary>
    public static string? SerializeAndRedact(object? value, JsonSerializerOptions? options = null)
    {
        if (value is null) return null;
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), options ?? DefaultSerializerOptions);
        if (node is null) return null;
        RedactNode(node);
        return node.ToJsonString();
    }

    private static void RedactNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (IsSensitiveKey(key)) obj[key] = Mask;
                    else if (obj[key] is JsonNode child) RedactNode(child);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr)
                    if (item is not null) RedactNode(item);
                break;
        }
    }

    private static IEnumerable<string> SplitWords(string key) =>
        WordSplitter().Matches(key).Select(m => m.Value.ToLowerInvariant());

    // Upper-case runs (e.g. "OTP" in "OTPCode"), capitalised words, lower-case runs, digit runs.
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")]
    private static partial Regex WordSplitter();
}
