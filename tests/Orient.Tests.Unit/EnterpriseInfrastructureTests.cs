using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orient.Domain;
using Orient.Infrastructure.Broadcasts;
using Orient.Infrastructure.DeviceSecurity;
using Orient.Infrastructure.Push;
using Orient.Infrastructure.SalarySlips;

namespace Orient.Tests.Unit;

/// <summary>Pure helpers of the enterprise Infrastructure services (no database).</summary>
public sealed class EnterpriseInfrastructureTests
{
    [Theory]
    [InlineData("CARD123_2026-10.pdf", "CARD123", 2026, 10)]
    [InlineData("ab-12_202601.PDF", "ab-12", 2026, 1)]
    public void Salary_slip_file_names_follow_the_import_rule(string name, string card, int year, int month)
    {
        var p = SalarySlipImportService.ParseName(name);
        Assert.Equal((card, year, month), p!.Value);
    }

    [Theory]
    [InlineData("CARD123_2026-13.pdf")]
    [InlineData("CARD123-2026-10.pdf")]
    [InlineData("../CARD_2026-10.pdf")]
    [InlineData("CARD_1999-10.pdf")]
    [InlineData("CARD_2026-10.pdf.exe")]
    public void Bad_salary_slip_names_are_refused(string name) => Assert.Null(SalarySlipImportService.ParseName(name));

    [Fact]
    public void Card_numbers_compare_case_and_separator_insensitively_and_grants_are_hashed()
    {
        Assert.Equal(SalarySlipService.NormalizeCard(" ab-12 3 "), SalarySlipService.NormalizeCard("AB123"));
        var h = SalarySlipService.HashGrant("token");
        Assert.Equal(64, h.Length);
        Assert.Equal(h.ToLowerInvariant(), h);
    }

    [Fact]
    public void Server_derived_gps_event_ids_are_deterministic_per_sample_and_reason()
    {
        var id = Guid.NewGuid();
        Assert.Equal(DeviceSecurityService.ServerEventId(id, "ImpossibleSpeed"), DeviceSecurityService.ServerEventId(id, "ImpossibleSpeed"));
        Assert.NotEqual(DeviceSecurityService.ServerEventId(id, "ImpossibleSpeed"), DeviceSecurityService.ServerEventId(id, "SuspiciousJump"));
    }

    [Fact]
    public void Broadcast_target_kinds_follow_the_create_permission()
    {
        Assert.Equal(BroadcastTargetKinds.Every, BroadcastTargeting.AllowedKinds(new HashSet<string> { Permissions.BroadcastCreateAll }));
        Assert.DoesNotContain(BroadcastTargetKinds.All, BroadcastTargeting.AllowedKinds(new HashSet<string> { Permissions.BroadcastCreateDept }));
        Assert.Equal(new[] { BroadcastTargetKinds.Employees, BroadcastTargetKinds.Groups }, BroadcastTargeting.AllowedKinds(new HashSet<string> { Permissions.BroadcastCreateTeam }));
        Assert.Empty(BroadcastTargeting.AllowedKinds(new HashSet<string> { Permissions.BroadcastView }));
    }

    [Fact]
    public void Fcm_jwt_bearer_assertion_is_rs256_signed_with_the_service_account_key()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var now = new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
        var jwt = FcmPushSender.CreateAssertion("svc@example.iam.gserviceaccount.com", pem, "https://oauth2.googleapis.com/token", now);
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        static byte[] B64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        using var header = JsonDocument.Parse(B64(parts[0]));
        Assert.Equal("RS256", header.RootElement.GetProperty("alg").GetString());
        using var payload = JsonDocument.Parse(B64(parts[1]));
        Assert.Equal("https://www.googleapis.com/auth/firebase.messaging", payload.RootElement.GetProperty("scope").GetString());
        Assert.Equal(3600, payload.RootElement.GetProperty("exp").GetInt64() - payload.RootElement.GetProperty("iat").GetInt64());
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), B64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public async Task No_push_sender_never_claims_acceptance()
    {
        var r = await new NoPushSender().SendAsync("t", new PushMessage("a", "b", NotificationChannels.Normal, new Dictionary<string, string>()), CancellationToken.None);
        Assert.False(r.Accepted);
    }
}
