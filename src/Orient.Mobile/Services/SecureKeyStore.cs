using System.Security.Cryptography;
using Orient.Mobile.Core;

namespace Orient.Mobile.Services;

/// <summary>
/// Per-install secrets kept in MAUI SecureStorage (Android: EncryptedSharedPreferences backed by an Android Keystore key).
/// Nothing here is hard-coded; every key is generated randomly on first use.
/// android:allowBackup is false so these keys are never restored onto another device.
/// </summary>
public sealed class SecureKeyStore
{
    private const string DeviceIdKey = "orient.device_id";
    private const string DbKeyName = "orient.db_key";
    private const string EvidenceKeyName = "orient.evidence_key";
    private const string TokenKeyName = "orient.token_key";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Guid? _deviceId;
    private byte[]? _dbKey, _evidenceKey, _tokenKey;

    public async Task<Guid> GetDeviceIdAsync()
    {
        if (_deviceId.HasValue) return _deviceId.Value;
        await _lock.WaitAsync();
        try
        {
            var s = await SecureStorage.Default.GetAsync(DeviceIdKey);
            if (!Guid.TryParse(s, out var id))
            {
                id = Guid.NewGuid();
                await SecureStorage.Default.SetAsync(DeviceIdKey, id.ToString());
            }
            _deviceId = id;
            return id;
        }
        finally { _lock.Release(); }
    }

    public async Task<byte[]> GetDatabaseKeyAsync() => _dbKey ??= await GetOrCreateKeyAsync(DbKeyName);
    public async Task<byte[]> GetEvidenceKeyAsync() => _evidenceKey ??= await GetOrCreateKeyAsync(EvidenceKeyName);
    public async Task<byte[]> GetTokenKeyAsync() => _tokenKey ??= await GetOrCreateKeyAsync(TokenKeyName);

    /// <summary>Encrypts a short secret (token) for storage in the DB (defence in depth on top of SQLCipher).</summary>
    public async Task<string?> ProtectAsync(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var key = await GetTokenKeyAsync();
        return Convert.ToBase64String(EvidenceCrypto.Encrypt(System.Text.Encoding.UTF8.GetBytes(value), key));
    }

    public async Task<string?> UnprotectAsync(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var key = await GetTokenKeyAsync();
            return System.Text.Encoding.UTF8.GetString(EvidenceCrypto.Decrypt(Convert.FromBase64String(value), key));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private async Task<byte[]> GetOrCreateKeyAsync(string name)
    {
        await _lock.WaitAsync();
        try
        {
            var s = await SecureStorage.Default.GetAsync(name);
            if (!string.IsNullOrEmpty(s))
            {
                try
                {
                    var existing = Convert.FromBase64String(s);
                    if (existing.Length == EvidenceCrypto.KeyBytes) return existing;
                }
                catch (FormatException) { }
            }
            var key = RandomNumberGenerator.GetBytes(EvidenceCrypto.KeyBytes);
            await SecureStorage.Default.SetAsync(name, Convert.ToBase64String(key));
            return key;
        }
        finally { _lock.Release(); }
    }
}
