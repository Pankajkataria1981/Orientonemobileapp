using Orient.Contracts.Auth;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;

namespace Orient.Mobile.Services.Api;

/// <summary>Holds the access/refresh tokens. Persisted (AES-GCM + SQLCipher) in LocalSession; cached in memory.</summary>
public sealed class AuthTokenStore
{
    private readonly LocalDatabase _db;
    private readonly SecureKeyStore _keys;
    private string? _access, _refresh;
    private DateTime _accessExpiresUtc, _refreshExpiresUtc;
    private bool _loaded;

    public AuthTokenStore(LocalDatabase db, SecureKeyStore keys)
    {
        _db = db;
        _keys = keys;
    }

    public async Task EnsureLoadedAsync()
    {
        if (_loaded) return;
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s != null)
        {
            _access = await _keys.UnprotectAsync(s.AccessTokenEnc);
            _refresh = await _keys.UnprotectAsync(s.RefreshTokenEnc);
            _accessExpiresUtc = s.AccessTokenExpiresUtc;
            _refreshExpiresUtc = s.RefreshTokenExpiresUtc;
        }
        _loaded = true;
    }

    public string? AccessToken => _access;
    public string? RefreshToken => _refresh;
    public bool HasRefreshToken => !string.IsNullOrEmpty(_refresh) && _refreshExpiresUtc > DateTime.UtcNow;
    /// <summary>Access token valid for at least another 60 s.</summary>
    public bool AccessTokenFresh => !string.IsNullOrEmpty(_access) && _accessExpiresUtc > DateTime.UtcNow.AddSeconds(60);

    public async Task SaveAsync(LoginResponse r)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1) ?? new LocalSession { Id = 1 };
        s.AccessTokenEnc = await _keys.ProtectAsync(r.AccessToken);
        s.RefreshTokenEnc = await _keys.ProtectAsync(r.RefreshToken);
        s.AccessTokenExpiresUtc = r.AccessTokenExpiresUtc;
        s.RefreshTokenExpiresUtc = r.RefreshTokenExpiresUtc;
        if (r.OfflineUntilUtc > DateTime.MinValue) s.OfflineUntilUtc = r.OfflineUntilUtc;
        await conn.InsertOrReplaceAsync(s);
        _access = r.AccessToken;
        _refresh = r.RefreshToken;
        _accessExpiresUtc = r.AccessTokenExpiresUtc;
        _refreshExpiresUtc = r.RefreshTokenExpiresUtc;
        _loaded = true;
    }

    /// <summary>Wipes tokens AND the offline grant (used on DEVICE_REVOKED / logout).</summary>
    public async Task WipeAsync(bool wipeOfflineGrant)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s != null)
        {
            s.AccessTokenEnc = null;
            s.RefreshTokenEnc = null;
            s.AccessTokenExpiresUtc = DateTime.MinValue;
            s.RefreshTokenExpiresUtc = DateTime.MinValue;
            if (wipeOfflineGrant)
            {
                s.OfflineUntilUtc = DateTime.MinValue;
                s.PasswordVerifier = null;
                s.PinVerifier = null;
                s.BiometricEnabled = false;
            }
            await conn.UpdateAsync(s);
        }
        _access = _refresh = null;
        _accessExpiresUtc = _refreshExpiresUtc = DateTime.MinValue;
    }
}
