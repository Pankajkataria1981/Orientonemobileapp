using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Contracts.Auth;

namespace Orient.Mobile.Services.Api;

/// <summary>
/// Thin typed client for Orient.API (routes from Contracts.ApiRoutes, DTOs from Contracts).
/// Adds X-Device-Id / X-App-Version / X-Device-Clock-Utc / Accept-Language, bearer token with single-flight refresh,
/// classifies failures (transient vs permanent) and maps ProblemDetails "code" to ApiException.Code.
/// TLS validation is never disabled; an optional SHA-256 certificate pin can be configured for in-house self-signed certs.
/// </summary>
public sealed class ApiClient
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ServerConfig _config;
    private readonly SecureKeyStore _keys;
    private readonly AuthTokenStore _tokens;
    private readonly ILogger<ApiClient> _log;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private HttpClient? _http;
    private readonly object _httpLock = new();

    /// <summary>Raised when the server revoked the device or the refresh token is no longer valid.</summary>
    public event EventHandler<string>? SessionInvalidated;

    /// <summary>Raised whenever any request reached the server (used for clock-offset and "online" state).</summary>
    public event EventHandler<DateTimeOffset?>? ServerContact;

    /// <summary>Raised on HTTP 403 (code FORBIDDEN): the app's permission snapshot may be stale ⇒ access refresh.</summary>
    public event EventHandler<string>? Forbidden;

    /// <summary>
    /// Raised when a call failed for transport reasons: Unreachable = no HTTP response (network/timeout/TLS);
    /// otherwise the server answered 5xx/503. Used by the connectivity monitor (never a claimed cause).
    /// </summary>
    public event EventHandler<TransportFailure>? TransportFailed;

    public ApiClient(ServerConfig config, SecureKeyStore keys, AuthTokenStore tokens, ILogger<ApiClient> log)
    {
        _config = config;
        _keys = keys;
        _tokens = tokens;
        _log = log;
        _config.Changed += (_, _) => ResetHttp();
    }

    public static string AppVersionHeaderValue => $"{AppInfo.Current.VersionString}+{AppInfo.Current.BuildString}";

    /// <summary>Host name of the configured server (shown in "cannot reach" messages).</summary>
    public string ServerHost => _config.BaseUri.Host;

    private void ResetHttp()
    {
        lock (_httpLock)
        {
            _http?.Dispose();
            _http = null;
        }
    }

    private HttpClient Http
    {
        get
        {
            lock (_httpLock)
            {
                if (_http != null) return _http;
                var handler = new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    ServerCertificateCustomValidationCallback = ValidateCertificate
                };
                _http = new HttpClient(handler)
                {
                    BaseAddress = _config.BaseUri,
                    // Per-request timeouts are applied with linked tokens; this is only a hard upper bound.
                    Timeout = TimeSpan.FromMinutes(10)
                };
                return _http;
            }
        }
    }

    private bool ValidateCertificate(HttpRequestMessage req, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        var ok = CertificateAcceptable(_config.CertificatePinSha256, cert, errors);
        if (!ok) _log.LogWarning("Server certificate rejected ({Errors})", errors);
        return ok;
    }

    /// <summary>
    /// Normal chain validation when no pin is configured. With a pin, the leaf certificate's SHA-256 must match;
    /// for an in-house self-signed certificate that fails chain validation the pin match alone is accepted
    /// (host-name mismatch is never accepted). TLS validation is never switched off.
    /// </summary>
    public static bool CertificateAcceptable(string? pin, X509Certificate2? cert, SslPolicyErrors errors)
    {
        if (string.IsNullOrEmpty(pin)) return errors == SslPolicyErrors.None;
        if (cert == null) return false;
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
        var actual = Convert.ToHexStringLower(SHA256.HashData(cert.RawData));
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(actual), System.Text.Encoding.ASCII.GetBytes(pin));
    }

    /// <summary>Server setup "Test connection": GET health against a candidate address without saving it.</summary>
    public static async Task<string> ProbeAsync(Uri baseUri, string? pin, CancellationToken ct)
    {
        var normalizedPin = (pin ?? "").Replace(":", "").Replace(" ", "").Trim().ToLowerInvariant();
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => CertificateAcceptable(normalizedPin, cert, errors)
        };
        using var http = new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var resp = await http.GetAsync(ApiRoutes.Common.Health, ct);
            return $"HTTP {(int)resp.StatusCode}";
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new ApiException(ApiErrorKind.Certificate, "Certificate rejected", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(ApiErrorKind.Network, ex.Message, inner: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(ApiErrorKind.Timeout, "Timeout", inner: ex);
        }
    }

    // ------------------------------------------------------------------ public API

    public Task<T> GetAsync<T>(string route, bool auth = true, TimeSpan? timeout = null, CancellationToken ct = default) =>
        SendAsync<T>(() => new HttpRequestMessage(HttpMethod.Get, route), auth, timeout ?? TimeSpan.FromSeconds(30), ct);

    public Task<TResp> PostAsync<TReq, TResp>(string route, TReq body, bool auth = true, TimeSpan? timeout = null,
        CancellationToken ct = default, string? idempotencyKey = null) =>
        SendAsync<TResp>(() =>
        {
            var m = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body, options: Json) };
            if (idempotencyKey != null) m.Headers.TryAddWithoutValidation(ApiRoutes.IdempotencyHeader, idempotencyKey);
            return m;
        }, auth, timeout ?? TimeSpan.FromSeconds(45), ct);

    /// <summary>POSTs an already-serialised JSON payload (outbox rows store the exact Contracts DTO JSON).</summary>
    public Task<TResp> PostJsonAsync<TResp>(string route, string json, CancellationToken ct, string? idempotencyKey = null) =>
        SendAsync<TResp>(() =>
        {
            var m = new HttpRequestMessage(HttpMethod.Post, route)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            if (idempotencyKey != null) m.Headers.TryAddWithoutValidation(ApiRoutes.IdempotencyHeader, idempotencyKey);
            return m;
        }, auth: true, TimeSpan.FromSeconds(60), ct);

    public async Task PostAsync<TReq>(string route, TReq body, bool auth = true, CancellationToken ct = default)
    {
        using var resp = await SendRawAsync(() => new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body, options: Json) },
            auth, TimeSpan.FromSeconds(45), ct);
    }

    /// <summary>GET with extra request headers (e.g. the salary-slip grant). Header values are never logged.</summary>
    public Task<T> GetWithHeadersAsync<T>(string route, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default) =>
        SendAsync<T>(() => WithHeaders(new HttpRequestMessage(HttpMethod.Get, route), headers), auth: true, TimeSpan.FromSeconds(30), ct);

    /// <summary>Downloads a binary resource into memory (bounded by <paramref name="maxBytes"/>).</summary>
    public async Task<byte[]> DownloadBytesAsync(string route, IReadOnlyDictionary<string, string>? headers, long maxBytes, CancellationToken ct)
    {
        using var resp = await SendRawAsync(() => WithHeaders(new HttpRequestMessage(HttpMethod.Get, route), headers), true, TimeSpan.FromMinutes(5), ct,
            HttpCompletionOption.ResponseHeadersRead);
        if (resp.Content.Headers.ContentLength > maxBytes)
            throw new ApiException(ApiErrorKind.Validation, "File too large", resp.StatusCode, ErrorCodes.EvidenceTooLarge);
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > maxBytes) throw new ApiException(ApiErrorKind.Validation, "File too large", resp.StatusCode, ErrorCodes.EvidenceTooLarge);
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>POST multipart/form-data: string form fields plus one file part named "file".</summary>
    public Task<T> PostMultipartAsync<T>(string route, IEnumerable<KeyValuePair<string, string>> fields, byte[] content, string contentType,
        string fileName, CancellationToken ct, TimeSpan? timeout = null)
    {
        var fieldList = fields.ToList();
        return SendAsync<T>(() =>
        {
            var form = new MultipartFormDataContent();
            foreach (var f in fieldList) form.Add(new StringContent(f.Value), f.Key);
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
            return new HttpRequestMessage(HttpMethod.Post, route) { Content = form };
        }, auth: true, timeout ?? TimeSpan.FromMinutes(3), ct);
    }

    private static HttpRequestMessage WithHeaders(HttpRequestMessage m, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers != null)
            foreach (var h in headers) m.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return m;
    }

    /// <summary>PUT evidence/{id}: multipart with EvidenceUploadMetadata as form fields and the plain JPEG as "file".</summary>
    public Task<EvidenceUploadResult> UploadEvidenceAsync(Guid evidenceId, EvidenceUploadMetadata meta, byte[] content, string contentType, CancellationToken ct)
    {
        var route = ApiRoutes.Evidence.Upload.Replace("{evidenceId}", evidenceId.ToString());
        return SendAsync<EvidenceUploadResult>(() =>
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(((int)meta.OwnerType).ToString(CultureInfo.InvariantCulture)), "ownerType" },
                { new StringContent(meta.OwnerId.ToString()), "ownerId" },
                { new StringContent(((int)meta.Kind).ToString(CultureInfo.InvariantCulture)), "kind" },
                { new StringContent(meta.Sha256), "sha256" },
                { new StringContent(meta.CapturedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), "capturedUtc" }
            };
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", $"{evidenceId:N}{ExtensionFor(contentType)}");
            return new HttpRequestMessage(HttpMethod.Put, route) { Content = form };
        }, auth: true, TimeSpan.FromMinutes(3), ct);
    }

    /// <summary>Downloads a binary resource to a file (APK, logo). Returns the number of bytes written.</summary>
    public async Task<long> DownloadToFileAsync(string route, string path, bool auth, IProgress<double>? progress, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var resp = await SendRawAsync(() => WithHeaders(new HttpRequestMessage(HttpMethod.Get, route), headers), auth, TimeSpan.FromMinutes(15), ct,
            HttpCompletionOption.ResponseHeadersRead);
        var total = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(path);
        var buffer = new byte[81920];
        long written = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            written += n;
            if (total > 0) progress?.Report((double)written / total.Value);
        }
        return written;
    }

    // ------------------------------------------------------------------ core

    private async Task<T> SendAsync<T>(Func<HttpRequestMessage> factory, bool auth, TimeSpan timeout, CancellationToken ct)
    {
        using var resp = await SendRawAsync(factory, auth, timeout, ct);
        if (resp.StatusCode == HttpStatusCode.NoContent || resp.Content.Headers.ContentLength == 0)
            return default!;
        try
        {
            var result = await resp.Content.ReadFromJsonAsync<T>(Json, ct);
            return result!;
        }
        catch (JsonException ex)
        {
            throw new ApiException(ApiErrorKind.Server, "Invalid response from server", resp.StatusCode, ErrorCodes.ServerError, inner: ex);
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(Func<HttpRequestMessage> factory, bool auth, TimeSpan timeout, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        if (auth) await _tokens.EnsureLoadedAsync();
        for (var attempt = 0; ; attempt++)
        {
            string? usedToken = null;
            if (auth)
            {
                if (!_tokens.AccessTokenFresh) await RefreshAsync(_tokens.AccessToken, ct);
                usedToken = _tokens.AccessToken;
                if (string.IsNullOrEmpty(usedToken))
                    throw new ApiException(ApiErrorKind.NotSignedIn, "Not signed in");
            }

            using var req = factory();
            await AddHeadersAsync(req, usedToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            HttpResponseMessage resp;
            try
            {
                resp = await Http.SendAsync(req, completion, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                RaiseTransport(true, "Timeout");
                throw new ApiException(ApiErrorKind.Timeout, "The server did not respond in time");
            }
            catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException
                                                  || ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                                                  || ex.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase))
            {
                RaiseTransport(true, "TLS");
                throw new ApiException(ApiErrorKind.Certificate, "Secure connection to the server could not be verified", inner: ex);
            }
            catch (HttpRequestException ex)
            {
                RaiseTransport(true, ex.HttpRequestError.ToString());
                throw new ApiException(ApiErrorKind.Network, "Server not reachable", inner: ex);
            }
            catch (IOException ex)
            {
                RaiseTransport(true, "ConnectionInterrupted");
                throw new ApiException(ApiErrorKind.Network, "Connection interrupted", inner: ex);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                // A bare socket error ("Socket closed", "Connection reset") when the OS tears the socket down mid-request;
                // it is not wrapped in HttpRequestException/IOException, so classify it here as a transient network fault
                // (retryable, friendly message) instead of letting it surface as an unexpected error.
                RaiseTransport(true, "Socket " + ex.SocketErrorCode);
                throw new ApiException(ApiErrorKind.Network, "Connection interrupted", inner: ex);
            }

            ServerContact?.Invoke(this, resp.Headers.Date);

            if (resp.IsSuccessStatusCode) return resp;

            var problem = await ReadProblemAsync(resp, ct);
            if ((int)resp.StatusCode >= 500) RaiseTransport(false, "HTTP " + (int)resp.StatusCode + (problem.code is { } pc ? " " + pc : ""));
            if (resp.StatusCode == HttpStatusCode.Forbidden && auth)
            {
                try { Forbidden?.Invoke(this, problem.code ?? ErrorCodes.Forbidden); }
                catch (Exception ex) { _log.LogWarning(ex, "Forbidden handler failed"); }
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized && auth)
            {
                if (problem.code == ErrorCodes.DeviceRevoked)
                {
                    resp.Dispose();
                    await _tokens.WipeAsync(wipeOfflineGrant: true);
                    SessionInvalidated?.Invoke(this, ErrorCodes.DeviceRevoked);
                    throw new ApiException(ApiErrorKind.DeviceRevoked, problem.message ?? "Device revoked", HttpStatusCode.Unauthorized, ErrorCodes.DeviceRevoked);
                }
                if (attempt == 0)
                {
                    resp.Dispose();
                    await RefreshAsync(usedToken, ct, force: true);
                    continue; // retry once with the new token
                }
            }
            resp.Dispose();
            throw Map(resp.StatusCode, problem.code, problem.message, problem.errors);
        }
    }

    private void RaiseTransport(bool unreachable, string diagnostic)
    {
        try { TransportFailed?.Invoke(this, new TransportFailure(unreachable, diagnostic)); }
        catch (Exception ex) { _log.LogWarning(ex, "Transport failure handler failed"); }
    }

    private async Task AddHeadersAsync(HttpRequestMessage req, string? token)
    {
        var deviceId = await _keys.GetDeviceIdAsync();
        req.Headers.TryAddWithoutValidation(ApiRoutes.DeviceIdHeader, deviceId.ToString());
        req.Headers.TryAddWithoutValidation(ApiRoutes.AppVersionHeader, AppVersionHeaderValue);
        req.Headers.TryAddWithoutValidation(ApiRoutes.DeviceClockHeader, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        req.Headers.AcceptLanguage.Clear();
        req.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(LocalizationManager.Instance.CurrentLanguage));
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>Single-flight refresh: concurrent callers wait; if another caller already refreshed, nothing is sent.</summary>
    private async Task RefreshAsync(string? staleToken, CancellationToken ct, bool force = false)
    {
        await _refreshLock.WaitAsync(ct);
        try
        {
            if (_tokens.AccessToken != staleToken && _tokens.AccessTokenFresh) return; // someone else refreshed
            if (!force && _tokens.AccessTokenFresh) return;
            if (!_tokens.HasRefreshToken)
                throw new ApiException(ApiErrorKind.NotSignedIn, "Session expired. Please sign in again.");

            var body = new RefreshRequest { RefreshToken = _tokens.RefreshToken!, DeviceId = await _keys.GetDeviceIdAsync() };
            LoginResponse? r;
            try
            {
                r = await SendAsync<LoginResponse>(() => new HttpRequestMessage(HttpMethod.Post, ApiRoutes.Auth.Refresh)
                { Content = JsonContent.Create(body, options: Json) }, auth: false, TimeSpan.FromSeconds(30), ct);
            }
            catch (ApiException ex) when (!ex.IsTransient)
            {
                // Refresh token rejected (expired, reused, revoked): online session is over. Offline grant is kept
                // unless the device was revoked.
                var revoked = ex.Code == ErrorCodes.DeviceRevoked;
                await _tokens.WipeAsync(wipeOfflineGrant: revoked);
                SessionInvalidated?.Invoke(this, ex.Code ?? ErrorCodes.TokenInvalid);
                throw new ApiException(revoked ? ApiErrorKind.DeviceRevoked : ApiErrorKind.Unauthorized, ex.Message, ex.StatusCode, ex.Code);
            }
            if (r == null || string.IsNullOrEmpty(r.AccessToken))
                throw new ApiException(ApiErrorKind.Unauthorized, "Refresh failed", code: ErrorCodes.TokenInvalid);
            await _tokens.SaveAsync(r);
        }
        finally { _refreshLock.Release(); }
    }

    /// <summary>
    /// Forces a token refresh regardless of the current token's freshness. Used right after a password change: the
    /// change-password endpoint returns 204 with no token, so the access token is still the restricted
    /// (no-permissions) one — this swaps it for a full-permission token via the rotated refresh token.
    /// </summary>
    public Task ForceTokenRefreshAsync(CancellationToken ct = default) => RefreshAsync(_tokens.AccessToken, ct, force: true);

    private static async Task<(string? code, string? message, IReadOnlyDictionary<string, string[]>? errors)> ReadProblemAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text)) return (null, null, null);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null, null);
            string? code = null, msg = null;
            if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
            else if (root.TryGetProperty("extensions", out var ext) && ext.ValueKind == JsonValueKind.Object
                     && ext.TryGetProperty("code", out var c2) && c2.ValueKind == JsonValueKind.String) code = c2.GetString();
            if (root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String) msg = d.GetString();
            if (msg == null && root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) msg = t.GetString();
            Dictionary<string, string[]>? errors = null;
            if (root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                errors = new();
                foreach (var p in e.EnumerateObject())
                    errors[p.Name] = p.Value.ValueKind == JsonValueKind.Array
                        ? p.Value.EnumerateArray().Select(x => x.ToString()).ToArray()
                        : new[] { p.Value.ToString() };
            }
            return (code, msg, errors);
        }
        catch (JsonException) { return (null, null, null); }
    }

    private static ApiException Map(HttpStatusCode status, string? code, string? message, IReadOnlyDictionary<string, string[]>? errors)
    {
        var s = (int)status;
        var kind = code switch
        {
            ErrorCodes.DatabaseUnavailable => ApiErrorKind.DatabaseUnavailable,
            ErrorCodes.DeviceRevoked => ApiErrorKind.DeviceRevoked,
            ErrorCodes.RateLimited => ApiErrorKind.RateLimited,
            _ => status switch
            {
                HttpStatusCode.ServiceUnavailable => ApiErrorKind.DatabaseUnavailable,
                HttpStatusCode.TooManyRequests => ApiErrorKind.RateLimited,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => ApiErrorKind.Timeout,
                HttpStatusCode.Unauthorized => ApiErrorKind.Unauthorized,
                HttpStatusCode.Forbidden => ApiErrorKind.Forbidden,
                HttpStatusCode.NotFound => ApiErrorKind.NotFound,
                HttpStatusCode.Conflict => ApiErrorKind.Conflict,
                _ when s >= 500 => ApiErrorKind.Server,
                _ => ApiErrorKind.Validation
            }
        };
        return new ApiException(kind, message ?? $"HTTP {s}", status, code, errors);
    }

    private static string ExtensionFor(string contentType) => contentType switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "application/pdf" => ".pdf",
        "audio/mp4" or "audio/m4a" => ".m4a",
        _ => ".bin"
    };
}
