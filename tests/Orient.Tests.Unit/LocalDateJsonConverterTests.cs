using System.Text.Json;
using Orient.Contracts;
using Xunit;

namespace Orient.Tests.Unit;

/// <summary>Calendar dates must survive the phone (IST) -> API (UTC-normalising JSON) round trip unchanged.</summary>
public class LocalDateJsonConverterTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Old_client_payload_with_IST_offset_is_read_as_the_written_calendar_day()
    {
        // Exactly what app 1.0.x sent for "today" in India: refused before as "past date" (read as 18-Nov 18:30 UTC).
        var json = """{"fromDateLocal":"2026-11-19T00:00:00+05:30","toDateLocal":"2026-11-19T00:00:00+05:30"}""";
        var r = JsonSerializer.Deserialize<LeaveSubmitRequest>(json, Web)!;
        Assert.Equal(new DateTime(2026, 11, 19), r.FromDateLocal);
        Assert.Equal(new DateTime(2026, 11, 19), r.ToDateLocal);
    }

    [Fact]
    public void Local_kind_date_is_written_as_plain_date()
    {
        var r = new LeaveSubmitRequest { FromDateLocal = DateTime.SpecifyKind(new DateTime(2026, 11, 19), DateTimeKind.Local) };
        var json = JsonSerializer.Serialize(r, Web);
        Assert.Contains("\"fromDateLocal\":\"2026-11-19\"", json);
        Assert.Contains("\"toDateLocal\":null", json);
    }

    [Fact]
    public void Date_of_birth_keeps_its_day()
    {
        var json = """{"dateOfBirth":"1990-05-15T00:00:00+05:30","dateOfJoining":"2022-04-01"}""";
        var r = JsonSerializer.Deserialize<SalarySlipVerifyRequest>(json, Web)!;
        Assert.Equal(new DateTime(1990, 5, 15), r.DateOfBirth);
        Assert.Equal(new DateTime(2022, 4, 1), r.DateOfJoining);
    }

    [Theory]
    [InlineData("\"19-11-2026\"")]
    [InlineData("\"abc\"")]
    [InlineData("12")]
    public void Invalid_values_are_rejected(string value)
    {
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<LeaveSubmitRequest>($$"""{"fromDateLocal":{{value}}}""", Web));
    }
}

