using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Orient.Domain;

namespace Orient.Infrastructure.Security;

public sealed record TokenSubject(
    int EmployeeId,
    string EmployeeCode,
    string FullName,
    Guid DeviceId,
    Guid SessionId,
    int? DepartmentId,
    string DataScope,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> Permissions)
{
    /// <summary>
    /// True when the employee must change the password (temporary/expired password). The token then carries
    /// <see cref="OrientExtraClaims.PasswordChangeRequired"/> and the API only allows change-password / me / logout.
    /// </summary>
    public bool PasswordChangeRequired { get; init; }
}

/// <summary>Claims added by the API on top of <see cref="OrientClaims"/>.</summary>
public static class OrientExtraClaims
{
    public const string PasswordChangeRequired = "pwd_chg";
}

public sealed record IssuedRefreshToken(string Token, byte[] Hash, DateTime ExpiresUtc);

public interface ITokenService
{
    (string Token, DateTime ExpiresUtc) CreateAccessToken(TokenSubject subject, TimeSpan lifetime);
    IssuedRefreshToken CreateRefreshToken(TimeSpan lifetime);
    TokenValidationParameters ValidationParameters { get; }
}

/// <summary>
/// Issues short-lived HS256 JWT access tokens (OIDC-style claims) and opaque 256-bit refresh tokens.
/// Only the SHA-256 hash of a refresh token is ever stored (AppRefreshToken.TokenHash).
/// </summary>
public sealed class TokenService : ITokenService
{
    private readonly JwtOptions _options;
    private readonly SymmetricSecurityKey _key;

    public TokenService(IOptions<JwtOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.SigningKey))
            throw new InvalidOperationException("Jwt:SigningKey is not configured (Base64, >= 32 bytes). Set environment variable Jwt__SigningKey.");
        byte[] keyBytes;
        try { keyBytes = Convert.FromBase64String(_options.SigningKey); }
        catch (FormatException) { throw new InvalidOperationException("Jwt:SigningKey must be Base64."); }
        if (keyBytes.Length < 32) throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes.");
        _key = new SymmetricSecurityKey(keyBytes) { KeyId = Convert.ToHexString(SHA256.HashData(keyBytes))[..16] };

        ValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            ValidAudience = _options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _key,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = OrientClaims.EmployeeCode,
            RoleClaimType = ClaimTypes.Role,
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 }
        };
    }

    public TokenValidationParameters ValidationParameters { get; }

    public (string Token, DateTime ExpiresUtc) CreateAccessToken(TokenSubject s, TimeSpan lifetime)
    {
        var now = DateTime.UtcNow;
        var expires = now.Add(lifetime);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, s.EmployeeId.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(OrientClaims.EmployeeId, s.EmployeeId.ToString()),
            new(OrientClaims.EmployeeCode, s.EmployeeCode),
            new(JwtRegisteredClaimNames.Name, s.FullName),
            new(OrientClaims.DeviceId, s.DeviceId.ToString()),
            new(OrientClaims.SessionId, s.SessionId.ToString()),
            new(OrientClaims.DataScope, s.DataScope)
        };
        if (s.PasswordChangeRequired) claims.Add(new Claim(OrientExtraClaims.PasswordChangeRequired, "1"));
        if (s.DepartmentId is { } d) claims.Add(new Claim(OrientClaims.DepartmentId, d.ToString()));
        claims.AddRange(s.Roles.Select(r => new Claim(ClaimTypes.Role, r)));
        claims.AddRange(s.Permissions.Select(p => new Claim(OrientClaims.Permission, p)));

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = now,
            IssuedAt = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)
        });
        return (token, expires);
    }

    public IssuedRefreshToken CreateRefreshToken(TimeSpan lifetime)
    {
        var raw = RandomNumberGenerator.GetBytes(32);
        var token = Base64UrlEncoder.Encode(raw);
        return new IssuedRefreshToken(token, HashRefreshToken(token), DateTime.UtcNow.Add(lifetime));
    }

    public static byte[] HashRefreshToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Lower-case hex (CHAR(64)) form stored in AppRefreshToken.TokenHash.</summary>
    public static string HashRefreshTokenHex(string token) => Convert.ToHexString(HashRefreshToken(token)).ToLowerInvariant();
}
