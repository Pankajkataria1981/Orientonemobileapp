using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orient.Contracts;

/// <summary>
/// Calendar dates (leave dates, bill date, date of birth/joining, planned visit date) are NOT instants: they are written
/// as "yyyy-MM-dd" and read by their calendar part only. Without this, a phone in India sent 19-Nov 00:00 as
/// "2026-11-19T00:00:00+05:30", the API normalised it to UTC (18-Nov 18:30) and "today" became "yesterday"
/// (leave refused as backdated, wrong DOB in salary-slip verification). Older clients that still send a time and offset
/// are read by the date they wrote, so the server accepts them correctly too.
/// </summary>
public sealed class LocalDateJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("A date (yyyy-MM-dd) was expected.");
        return Parse(reader.GetString());
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    internal static DateTime Parse(string? s)
    {
        s = s?.Trim();
        if (s is null || s.Length < 10) throw new JsonException("A date (yyyy-MM-dd) was expected.");
        // The calendar part as written by the sender, whatever time/offset follows it.
        if (!DateTime.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new JsonException($"'{s}' is not a valid date (yyyy-MM-dd).");
        return DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
    }
}

/// <summary>Nullable variant of <see cref="LocalDateJsonConverter"/>.</summary>
public sealed class NullableLocalDateJsonConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("A date (yyyy-MM-dd) was expected.");
        var s = reader.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : LocalDateJsonConverter.Parse(s);
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}
