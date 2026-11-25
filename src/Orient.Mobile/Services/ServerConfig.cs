using Orient.Mobile.Core;

namespace Orient.Mobile.Services;

/// <summary>
/// Server address, optional certificate pin and the device setup PIN.
/// The setup PIN is chosen by the IT administrator during first-run setup (never hard-coded);
/// only its PBKDF2 verifier is stored. Changing the server later requires that PIN.
/// </summary>
public sealed class ServerConfig
{
    public const string DefaultBaseUrl = "https://orientai.orientfashions.com:5443/";
    private const string UrlKey = "orient.server_url";
    private const string PinKey = "orient.cert_pin_sha256";
    private const string SetupPinKey = "orient.setup_pin_verifier";
    private const string ConfiguredKey = "orient.server_configured";

    public event EventHandler? Changed;

    public bool IsConfigured => Preferences.Default.Get(ConfiguredKey, false);

    public Uri BaseUri
    {
        get
        {
            var s = Preferences.Default.Get(UrlKey, DefaultBaseUrl);
            return TryNormalize(s, out var u) ? u : new Uri(DefaultBaseUrl);
        }
    }

    /// <summary>Lower-case hex SHA-256 of the server certificate (DER). Empty = normal CA validation only.</summary>
    public string CertificatePinSha256 => Preferences.Default.Get(PinKey, "");

    public async Task<bool> HasSetupPinAsync() => !string.IsNullOrEmpty(await SecureStorage.Default.GetAsync(SetupPinKey));

    public async Task<bool> VerifySetupPinAsync(string pin) =>
        OfflineUnlockVerifier.Verify(pin, await SecureStorage.Default.GetAsync(SetupPinKey));

    public async Task SaveAsync(string url, string? certPin, string? newSetupPin)
    {
        if (!TryNormalize(url, out var uri)) throw new ArgumentException("Invalid server address", nameof(url));
        Preferences.Default.Set(UrlKey, uri.ToString());
        var pin = (certPin ?? "").Replace(":", "").Replace(" ", "").Trim().ToLowerInvariant();
        Preferences.Default.Set(PinKey, pin);
        if (!string.IsNullOrEmpty(newSetupPin))
            await SecureStorage.Default.SetAsync(SetupPinKey, OfflineUnlockVerifier.Create(newSetupPin));
        Preferences.Default.Set(ConfiguredKey, true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>HTTPS only. Adds a trailing slash so relative routes resolve under the base path.</summary>
    public static bool TryNormalize(string? input, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!s.EndsWith('/')) s += "/";
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return false;
        uri = u;
        return true;
    }
}
