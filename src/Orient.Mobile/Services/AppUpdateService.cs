using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Mobile.Data;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services;

/// <summary>
/// In-app update (ARCHITECTURE §12): GET app/latest → prompt (mandatory updates block normal use, but Pending Uploads
/// and sync keep working) → download APK to cache → verify SHA-256 against Release.Sha256 → Android package installer.
/// Android itself verifies the APK is signed with the same key as the installed app.
/// </summary>
public sealed class AppUpdateService
{
    private readonly ApiClient _api;
    private readonly LocalDatabase _db;
    private readonly IApkInstaller _installer;
    private readonly AppState _state;
    private readonly ILogger<AppUpdateService> _log;
    private readonly AuthTokenStore _tokens;

    public AppUpdateService(ApiClient api, LocalDatabase db, IApkInstaller installer, AppState state, ILogger<AppUpdateService> log, AuthTokenStore tokens)
    {
        _tokens = tokens;
        _api = api;
        _db = db;
        _installer = installer;
        _state = state;
        _log = log;
    }

    public static int CurrentVersionCode => int.TryParse(AppInfo.Current.BuildString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public LatestAppResponse? Latest { get; private set; }

    public async Task<LatestAppResponse?> CheckAsync(CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return await LoadCachedMandatoryAsync();
        var route = $"{ApiRoutes.AppUpdate.Latest}?platform=android&versionCode={CurrentVersionCode.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            // Security review M-01: the API requires authentication for update checks unless AllowAnonymousDownload is set,
            // so send the bearer token whenever a session exists (anonymous only before first sign-in).
            await _tokens.EnsureLoadedAsync();
            var resp = await _api.GetAsync<LatestAppResponse>(route, auth: _tokens.HasRefreshToken, ct: ct);
            Latest = resp;
            await _db.SetStateTimeAsync(StateKeys.LastUpdateCheckUtc, DateTime.UtcNow);
            var mandatory = resp is { UpdateAvailable: true, UpdateRequired: true } && resp.Release != null && resp.Release.VersionCode > CurrentVersionCode;
            await _db.SetStateAsync(StateKeys.PendingMandatoryUpdate, mandatory ? JsonSerializer.Serialize(resp, ApiClient.Json) : "");
            MainThread.BeginInvokeOnMainThread(() => _state.MandatoryUpdatePending = mandatory);
            return resp;
        }
        catch (ApiException ex)
        {
            _log.LogInformation("Update check failed: {Err}", ex.Message);
            return await LoadCachedMandatoryAsync();
        }
    }

    /// <summary>A mandatory update seen earlier stays enforced while offline.</summary>
    private async Task<LatestAppResponse?> LoadCachedMandatoryAsync()
    {
        var json = await _db.GetStateAsync(StateKeys.PendingMandatoryUpdate);
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            var resp = JsonSerializer.Deserialize<LatestAppResponse>(json, ApiClient.Json);
            var stillNeeded = resp?.Release != null && resp.Release.VersionCode > CurrentVersionCode;
            MainThread.BeginInvokeOnMainThread(() => _state.MandatoryUpdatePending = stillNeeded);
            Latest = stillNeeded ? resp : null;
            return Latest;
        }
        catch (JsonException) { return null; }
    }

    public bool CanInstall => _installer.CanRequestPackageInstalls();
    public void OpenInstallPermission() => _installer.OpenInstallPermissionSettings();

    /// <summary>Downloads and verifies the APK, then launches the system installer. Throws on hash mismatch.</summary>
    public async Task DownloadAndInstallAsync(AppReleaseDto release, IProgress<double>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, "updates");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "*.apk")) { try { File.Delete(old); } catch (IOException) { } }
        var path = Path.Combine(dir, $"orient-fieldforce-{release.VersionCode.ToString(CultureInfo.InvariantCulture)}.apk");
        var route = !string.IsNullOrWhiteSpace(release.DownloadPath)
            ? release.DownloadPath.TrimStart('/')
            : ApiRoutes.AppUpdate.Download.Replace("{releaseId}", release.ReleaseId.ToString(CultureInfo.InvariantCulture));
        await _api.DownloadToFileAsync(route, path, auth: true, progress, ct);

        string actual;
        await using (var fs = File.OpenRead(path))
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        if (!string.Equals(actual, release.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            throw new InvalidDataException(LocalizationManager.T("Update_HashMismatch"));
        }
        if (release.FileSizeBytes > 0 && new FileInfo(path).Length != release.FileSizeBytes)
        {
            File.Delete(path);
            throw new InvalidDataException(LocalizationManager.T("Update_HashMismatch"));
        }
        // Security review L-05: refuse an APK that is not this app signed with the same certificate, even when the server
        // published it (a compromised portal account cannot push a different app through the updater).
        if (_installer.CheckSameSigner(path) is { } signerProblem)
        {
            _log.LogWarning("Update {Version} rejected: {Reason}", release.VersionCode, signerProblem);
            File.Delete(path);
            throw new InvalidDataException(LocalizationManager.T("Update_SignerMismatch"));
        }
        var installProblem = await _installer.InstallAsync(path, ct);
        if (installProblem is not null)
            throw new InvalidOperationException(installProblem);
    }
}
