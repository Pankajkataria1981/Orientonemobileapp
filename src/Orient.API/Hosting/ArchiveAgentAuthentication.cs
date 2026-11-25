using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orient.API.Hosting;

/// <summary>Constants for the office archive agent's API-key authentication (Option B photo offload).</summary>
public static class ArchiveAgentDefaults
{
    public const string Scheme = "ArchiveAgent";
    public const string Policy = "ArchiveAgent";
    public const string Role = "ArchiveAgent";
    public const string HeaderName = "X-Archive-Agent-Key";
    /// <summary>Config key holding the SHA-256 hex of the agent key. Empty/absent ⇒ the archive endpoints are disabled.</summary>
    public const string HashConfigKey = "ArchiveAgent:ApiKeyHash";

    /// <summary>SHA-256 (lower-case hex) of a plaintext key. Only the hash is stored in config; the key itself never is.</summary>
    public static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
}

/// <summary>
/// Authenticates the office archive agent by a shared API key sent in the <c>X-Archive-Agent-Key</c> header, compared
/// in constant time against the configured SHA-256 hash. No hash configured ⇒ no result ⇒ the archive endpoints stay 401.
/// This scheme carries no device requirement, so the ArchiveAgent policy must be applied explicitly on the controller.
/// </summary>
public sealed class ArchiveAgentAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory loggerFactory, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var configuredHashHex = configuration[ArchiveAgentDefaults.HashConfigKey];
        if (string.IsNullOrWhiteSpace(configuredHashHex)) return Task.FromResult(AuthenticateResult.NoResult()); // feature off

        if (!Request.Headers.TryGetValue(ArchiveAgentDefaults.HeaderName, out var provided) || string.IsNullOrEmpty(provided))
            return Task.FromResult(AuthenticateResult.NoResult());

        byte[] expected;
        try { expected = Convert.FromHexString(configuredHashHex.Trim()); }
        catch (FormatException)
        {
            Logger.LogError("{Key} is not valid hex; archive agent authentication is disabled.", ArchiveAgentDefaults.HashConfigKey);
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(provided.ToString()));
        if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
            return Task.FromResult(AuthenticateResult.Fail("Invalid archive agent key."));

        var identity = new ClaimsIdentity(ArchiveAgentDefaults.Scheme);
        identity.AddClaim(new Claim(ClaimTypes.Name, "archive-agent"));
        identity.AddClaim(new Claim(ClaimTypes.Role, ArchiveAgentDefaults.Role));
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), ArchiveAgentDefaults.Scheme);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
