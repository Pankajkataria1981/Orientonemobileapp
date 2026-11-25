using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;

namespace Orient.Infrastructure.Push;

/// <summary>Section "Push". Credentials are NEVER committed: the service-account JSON lives outside the repository.</summary>
public sealed class PushOptions
{
    public const string Section = "Push";
    public FcmOptions Fcm { get; set; } = new();
}

public sealed class FcmOptions
{
    /// <summary>Absolute path of the Google service-account JSON (readable only by the service account). Empty = push disabled.</summary>
    public string ServiceAccountPath { get; set; } = "";
    /// <summary>Firebase project id. Empty = push disabled.</summary>
    public string ProjectId { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 20;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ServiceAccountPath) && !string.IsNullOrWhiteSpace(ProjectId);
}

/// <summary>A data message. Title/body never contain more than the inbox shows (design §6).</summary>
public sealed record PushMessage(string Title, string Body, string AndroidChannel, IReadOnlyDictionary<string, string> Data, bool HighPriority = false);

/// <param name="Accepted">The provider accepted the message (NOT delivery, NOT read).</param>
/// <param name="PermanentFailure">The token is invalid/unregistered: do not retry this token.</param>
public sealed record PushResult(bool Accepted, bool PermanentFailure, string? ProviderResponse);

/// <summary>Push transport. <see cref="NoPushSender"/> when not configured: the app then pulls the inbox (sync/heartbeat/WorkManager).</summary>
public interface IPushSender
{
    bool Enabled { get; }
    Task<PushResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct);
}

public sealed class NoPushSender : IPushSender
{
    public bool Enabled => false;
    public Task<PushResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct) =>
        Task.FromResult(new PushResult(false, false, "Push not configured (Push:Fcm); the app pulls its inbox."));
}

/// <summary>
/// Firebase Cloud Messaging HTTP v1. OAuth2 access token via the JWT-bearer grant (RS256 assertion signed with the
/// service-account private key), cached until 5 minutes before expiry. Only DATA messages are sent so the app chooses
/// the notification channel (orient_normal / orient_important / orient_emergency).
/// </summary>
public sealed class FcmPushSender(HttpClient http, IOptions<PushOptions> options, ILogger<FcmPushSender> logger) : IPushSender
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTime _accessTokenExpiresUtc;

    public bool Enabled => options.Value.Fcm.IsConfigured && File.Exists(options.Value.Fcm.ServiceAccountPath);

    private sealed record ServiceAccount(string ClientEmail, string PrivateKeyPem, string TokenUri);

    private ServiceAccount LoadAccount()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(options.Value.Fcm.ServiceAccountPath));
        var root = doc.RootElement;
        return new ServiceAccount(
            root.GetProperty("client_email").GetString() ?? throw new InvalidOperationException("client_email missing"),
            root.GetProperty("private_key").GetString() ?? throw new InvalidOperationException("private_key missing"),
            root.TryGetProperty("token_uri", out var t) && t.GetString() is { Length: > 0 } uri ? uri : "https://oauth2.googleapis.com/token");
    }

    /// <summary>RS256 JWT assertion for the OAuth2 JWT-bearer grant (RFC 7523).</summary>
    public static string CreateAssertion(string clientEmail, string privateKeyPem, string audience, DateTime nowUtc)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var iat = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new { iss = clientEmail, scope = Scope, aud = audience, iat, exp = iat + 3600 }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var sig = rsa.SignData(Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + B64(sig);
    }

    private async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && DateTime.UtcNow < _accessTokenExpiresUtc) return _accessToken;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_accessToken is not null && DateTime.UtcNow < _accessTokenExpiresUtc) return _accessToken;
            var account = LoadAccount();
            var assertion = CreateAssertion(account.ClientEmail, account.PrivateKeyPem, account.TokenUri, DateTime.UtcNow);
            using var resp = await http.PostAsync(account.TokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = assertion
            }), ct);
            var body = await resp.Content.ReadFromJsonAsync<JsonObject>(ct);
            if (!resp.IsSuccessStatusCode || body?["access_token"]?.GetValue<string>() is not { Length: > 0 } token)
                throw new InvalidOperationException($"FCM OAuth token request failed: HTTP {(int)resp.StatusCode}");
            var expires = body["expires_in"]?.GetValue<int>() ?? 3600;
            _accessToken = token;
            _accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expires - 300));
            return token;
        }
        finally { _tokenLock.Release(); }
    }

    public async Task<PushResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct)
    {
        if (!Enabled) return new PushResult(false, false, "Push not configured.");
        var fcm = options.Value.Fcm;
        var data = new JsonObject
        {
            ["title"] = message.Title, ["body"] = message.Body, ["channel"] = message.AndroidChannel
        };
        foreach (var kv in message.Data) data[kv.Key] = kv.Value;
        var payload = new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["token"] = deviceToken,
                ["data"] = data,
                ["android"] = new JsonObject { ["priority"] = message.HighPriority ? "HIGH" : "NORMAL", ["ttl"] = "86400s" }
            }
        };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(fcm.ProjectId)}/messages:send")
            {
                Content = JsonContent.Create(payload)
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await AccessTokenAsync(ct));
            using var resp = await http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            var shortText = text.Length > 400 ? text[..400] : text;
            if (resp.IsSuccessStatusCode) return new PushResult(true, false, "accepted");
            var permanent = resp.StatusCode == HttpStatusCode.NotFound || text.Contains("UNREGISTERED", StringComparison.Ordinal)
                            || (resp.StatusCode == HttpStatusCode.BadRequest && text.Contains("INVALID_ARGUMENT", StringComparison.Ordinal));
            if (resp.StatusCode == HttpStatusCode.Unauthorized) _accessToken = null;
            return new PushResult(false, permanent, $"HTTP {(int)resp.StatusCode}: {shortText}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException or JsonException or CryptographicException)
        {
            logger.LogWarning(ex, "FCM send failed");
            return new PushResult(false, false, "transport error: " + ex.GetType().Name);
        }
    }
}

/// <summary>Best-effort push to every approved device (with a push token) of the given employees. Never throws.</summary>
public sealed class PushNotifier(IDbConnectionFactory factory, IPushSender sender, ILogger<PushNotifier> logger)
{
    public async Task<int> NotifyEmployeesAsync(IEnumerable<int> employeeIds, PushMessage message, CancellationToken ct)
    {
        if (!sender.Enabled) return 0;
        var ids = employeeIds.Distinct().ToList();
        if (ids.Count == 0) return 0;
        try
        {
            using var cn = await factory.OpenAsync(ct);
            var tokens = await cn.QueryAsync<string>(new CommandDefinition("""
                SELECT PushToken FROM dbo.AppDeviceRegistration WHERE EmployeeID IN @ids AND Status = 1 AND PushToken IS NOT NULL AND LEN(PushToken) > 0
                """, new { ids }, cancellationToken: ct));
            var accepted = 0;
            foreach (var t in tokens)
                if ((await sender.SendAsync(t, message, ct)).Accepted) accepted++;
            return accepted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Push notification failed");
            return 0;
        }
    }
}
