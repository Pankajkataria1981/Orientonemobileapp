using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

public sealed record SalaryVerifyOutcome(bool Verified, string? Message, DateTime? LockedUntilUtc);

/// <summary>
/// Salary slips (design §5). The verification grant lives in memory only (<see cref="SalaryGrantHolder"/>) and is sent in
/// the X-SalarySlip-Grant header. "View" downloads the PDF into the app-private shareable cache, opens it in an Android
/// PDF viewer through FileProvider with a read grant, and the copy is deleted when the employee returns (and on logout).
/// "Download" (salaryslip.download only) saves a copy to Downloads via MediaStore. Offline nothing is available unless
/// SalarySlipOfflineCacheEnabled, in which case slips are kept AES-GCM encrypted and wiped on logout.
/// Submitted card number / dates are never stored, logged or audited.
/// </summary>
public sealed class SalarySlipService
{
    private const string CachedListKey = "salary.list";
    private const long MaxPdfBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan UnlockValidity = TimeSpan.FromMinutes(5);

    private readonly ApiClient _api;
    private readonly SessionService _session;
    private readonly SettingsService _settings;
    private readonly LocalDatabase _db;
    private readonly SecureKeyStore _keys;
    private readonly IFileService _files;
    private readonly IDeviceAuthenticator _deviceAuth;
    private readonly SecurityEventService _audit;
    private readonly ILogger<SalarySlipService> _log;
    private readonly SalaryGrantHolder _grant = new();
    private DateTime _unlockedUtc = DateTime.MinValue;

    public SalarySlipService(ApiClient api, SessionService session, SettingsService settings, LocalDatabase db, SecureKeyStore keys, IFileService files,
        IDeviceAuthenticator deviceAuth, SecurityEventService audit, ILogger<SalarySlipService> log)
    {
        _api = api;
        _session = session;
        _settings = settings;
        _db = db;
        _keys = keys;
        _files = files;
        _deviceAuth = deviceAuth;
        _audit = audit;
        _log = log;
        _session.SignedOut += async (_, _) =>
        {
            try { await WipeAsync(); } catch (Exception ex) { _log.LogWarning(ex, "Salary slip wipe failed"); }
        };
    }

    private DateTime Now => _session.TrustedUtcNow ?? DateTime.UtcNow;
    public bool VerificationRequired => _settings.Current.GetBool(SettingKeys.SalarySlipVerificationRequired);
    public bool OfflineCacheEnabled => _settings.Current.GetBool(SettingKeys.SalarySlipOfflineCacheEnabled);
    public bool HasValidGrant => _grant.Get(Now) != null;
    public DateTime? GrantExpiresUtc => _grant.ExpiresUtc(Now);
    private static string CacheFolder => Path.Combine(FileSystem.AppDataDirectory, "slipcache");
    private string ViewFolder => Path.Combine(_files.ShareableCacheFolder, "slipview");

    // ------------------------------------------------------------------ device unlock gate

    /// <summary>
    /// Requires the phone's own unlock (biometric / screen-lock PIN, pattern or password) — or, when the phone has no secure
    /// lock screen, the app PIN or password — before salary data is shown. Valid for 5 minutes.
    /// </summary>
    public async Task<bool> EnsureDeviceUnlockAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _unlockedUtc < UnlockValidity) return true;
        bool ok;
        if (_deviceAuth.IsDeviceSecure)
        {
            var r = await _deviceAuth.ConfirmAsync(LocalizationManager.T("Salary_UnlockTitle"), LocalizationManager.T("Salary_UnlockSubtitle"), ct);
            ok = r == BiometricOutcome.Success;
            if (r is BiometricOutcome.NotAvailable or BiometricOutcome.Error) ok = await AppSecretAsync();
        }
        else ok = await AppSecretAsync();
        if (ok) _unlockedUtc = DateTime.UtcNow;
        return ok;
    }

    private async Task<bool> AppSecretAsync()
    {
        var usePin = _session.HasPin;
        var secret = await Dialogs.PromptAsync(LocalizationManager.T(usePin ? "Salary_EnterPin" : "Salary_EnterPassword"),
            LocalizationManager.T("Salary_UnlockTitle"), keyboard: usePin ? Keyboard.Numeric : Keyboard.Default, maxLength: 64);
        if (string.IsNullOrEmpty(secret)) return false;
        var ok = _session.VerifyLocalSecret(secret);
        if (!ok) await Dialogs.AlertAsync(LocalizationManager.T("Salary_UnlockFailed"));
        return ok;
    }

    // ------------------------------------------------------------------ verification

    public async Task<SalaryVerifyOutcome> VerifyAsync(string cardNumber, DateTime dob, DateTime doj, CancellationToken ct)
    {
        var req = new SalarySlipVerifyRequest { CardNumber = cardNumber.Trim(), DateOfBirth = dob.Date, DateOfJoining = doj.Date };
        SalarySlipVerifyResponse? resp;
        try
        {
            resp = await _api.PostAsync<SalarySlipVerifyRequest, SalarySlipVerifyResponse>(ApiRoutes.SalarySlips.Verify, req, ct: ct);
        }
        catch (ApiException ex) when (!ex.IsTransient && ex.Kind is not (ApiErrorKind.NotSignedIn or ApiErrorKind.Unauthorized or ApiErrorKind.DeviceRevoked))
        {
            await _audit.AuditAsync(PermissionModules.SalarySlip, "Verify", result: AuditEventResult.Failure, severity: AuditEventSeverity.Warning, category: AuditEventCategory.Security);
            // One generic message, whatever the reason (never which field was wrong).
            return new SalaryVerifyOutcome(false, LocalizationManager.T("Salary_VerifyFailed"), null);
        }
        if (resp is { Verified: true, Grant: { Length: > 0 } grant })
        {
            _grant.Set(grant, resp.ExpiresUtc, Now);
            await _audit.AuditAsync(PermissionModules.SalarySlip, "Verify", category: AuditEventCategory.Security);
            return new SalaryVerifyOutcome(true, null, null);
        }
        await _audit.AuditAsync(PermissionModules.SalarySlip, "Verify", result: AuditEventResult.Failure, severity: AuditEventSeverity.Warning, category: AuditEventCategory.Security);
        return new SalaryVerifyOutcome(false, LocalizationManager.T("Salary_VerifyFailed"), resp?.LockedUntilUtc);
    }

    private IReadOnlyDictionary<string, string>? GrantHeaders()
    {
        var g = _grant.Get(Now);
        return g == null ? null : new Dictionary<string, string> { [ApiRoutes.SalarySlips.GrantHeader] = g };
    }

    public void ClearGrant() => _grant.Clear();

    // ------------------------------------------------------------------ list

    /// <summary>Online list (grant header when required). Offline: the encrypted cache when enabled, else null.</summary>
    public async Task<(SalarySlipListResponse? List, bool FromCache)> ListAsync(CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
        {
            var headers = GrantHeaders();
            if (VerificationRequired && headers == null) return (null, false);
            var resp = headers == null
                ? await _api.GetAsync<SalarySlipListResponse>(ApiRoutes.SalarySlips.List, ct: ct)
                : await _api.GetWithHeadersAsync<SalarySlipListResponse>(ApiRoutes.SalarySlips.List, headers, ct);
            if (resp != null)
            {
                if (resp.OfflineCacheEnabled && OfflineCacheEnabled) await PutCachedListAsync(resp);
                else await WipeCacheAsync();
            }
            return (resp, false);
        }
        if (!OfflineCacheEnabled) return (null, false);
        return (await GetCachedListAsync(), true);
    }

    public bool IsCached(int slipId) => File.Exists(Path.Combine(CacheFolder, slipId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin"));

    // ------------------------------------------------------------------ view / download

    /// <summary>Opens the slip in a PDF viewer. Returns false when no viewer app is installed.</summary>
    public async Task<bool> ViewAsync(SalarySlipDto slip, bool cacheAllowed, CancellationToken ct)
    {
        CleanupViewFolder(TimeSpan.Zero);
        byte[] pdf;
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
        {
            pdf = await DownloadAsync(slip, SalarySlipDisposition.Inline, ct);
            if (cacheAllowed && OfflineCacheEnabled) await CacheAsync(slip.SalarySlipId, pdf);
        }
        else
        {
            pdf = await ReadCachedAsync(slip.SalarySlipId) ?? throw new ApiException(ApiErrorKind.Network, LocalizationManager.T("Salary_OfflineUnavailable"));
        }
        Directory.CreateDirectory(ViewFolder);
        // Random name, app-private cache; the viewer only gets a temporary read grant through FileProvider.
        var path = Path.Combine(ViewFolder, Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, pdf, ct);
        Array.Clear(pdf);
        await _audit.AuditAsync(PermissionModules.SalarySlip, "View", "SalarySlip", slip.SalarySlipId.ToString(System.Globalization.CultureInfo.InvariantCulture), category: AuditEventCategory.Security);
        return _files.OpenWithViewer(path, "application/pdf");
    }

    /// <summary>Saves the slip to the public Downloads folder (only with salaryslip.download and SalarySlipDownloadEnabled).</summary>
    public async Task<string> SaveToDownloadsAsync(SalarySlipDto slip, CancellationToken ct)
    {
        var pdf = await DownloadAsync(slip, SalarySlipDisposition.Attachment, ct);
        try
        {
            var where = await _files.SaveToDownloadsAsync(pdf, SalarySlipMonths.FileName(slip.SalaryYear, slip.SalaryMonth), "application/pdf", ct);
            await _audit.AuditAsync(PermissionModules.SalarySlip, "Download", "SalarySlip", slip.SalarySlipId.ToString(System.Globalization.CultureInfo.InvariantCulture), category: AuditEventCategory.Security);
            return where;
        }
        finally { Array.Clear(pdf); }
    }

    private async Task<byte[]> DownloadAsync(SalarySlipDto slip, string disposition, CancellationToken ct)
    {
        var route = ApiRoutes.SalarySlips.Pdf.Replace("{id}", slip.SalarySlipId.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "?disposition=" + disposition;
        var bytes = await _api.DownloadBytesAsync(route, GrantHeaders(), MaxPdfBytes, ct);
        if (!SalarySlipMonths.LooksLikePdf(bytes))
            throw new ApiException(ApiErrorKind.Server, LocalizationManager.T("Salary_NotPdf"));
        return bytes;
    }

    /// <summary>Deletes viewer copies older than <paramref name="minAge"/> (called when the employee returns to the app).</summary>
    public void CleanupViewFolder(TimeSpan minAge)
    {
        try
        {
            if (!Directory.Exists(ViewFolder)) return;
            foreach (var f in new DirectoryInfo(ViewFolder).EnumerateFiles())
                if (DateTime.UtcNow - f.LastWriteTimeUtc >= minAge) f.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogInformation("Viewer copy cleanup: {Err}", ex.Message); }
    }

    // ------------------------------------------------------------------ encrypted offline cache

    private async Task CacheAsync(int slipId, byte[] pdf)
    {
        Directory.CreateDirectory(CacheFolder);
        var key = await _keys.GetEvidenceKeyAsync();
        var ad = System.Text.Encoding.UTF8.GetBytes("salaryslip:" + slipId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await File.WriteAllBytesAsync(Path.Combine(CacheFolder, slipId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin"), EvidenceCrypto.Encrypt(pdf, key, ad));
    }

    private async Task<byte[]?> ReadCachedAsync(int slipId)
    {
        if (!OfflineCacheEnabled) return null;
        var path = Path.Combine(CacheFolder, slipId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin");
        if (!File.Exists(path)) return null;
        var key = await _keys.GetEvidenceKeyAsync();
        var ad = System.Text.Encoding.UTF8.GetBytes("salaryslip:" + slipId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try { return EvidenceCrypto.Decrypt(await File.ReadAllBytesAsync(path), key, ad); }
        catch (System.Security.Cryptography.CryptographicException) { File.Delete(path); return null; }
    }

    private async Task PutCachedListAsync(SalarySlipListResponse resp)
    {
        var conn = await _db.GetAsync();
        await conn.InsertOrReplaceAsync(new LocalMasters { Name = CachedListKey, Json = JsonSerializer.Serialize(resp, ApiClient.Json), DownloadedUtc = DateTime.UtcNow });
    }

    private async Task<SalarySlipListResponse?> GetCachedListAsync()
    {
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalMasters>(CachedListKey);
        if (row == null) return null;
        try { return JsonSerializer.Deserialize<SalarySlipListResponse>(row.Json, ApiClient.Json); }
        catch (JsonException) { return null; }
    }

    private async Task WipeCacheAsync()
    {
        try { if (Directory.Exists(CacheFolder)) Directory.Delete(CacheFolder, recursive: true); }
        catch (IOException ex) { _log.LogWarning("Salary cache wipe: {Err}", ex.Message); }
        var conn = await _db.GetAsync();
        await conn.DeleteAsync<LocalMasters>(CachedListKey);
    }

    /// <summary>Logout / sign-out: grant, viewer copies and the encrypted offline cache are removed.</summary>
    public async Task WipeAsync()
    {
        _grant.Clear();
        _unlockedUtc = DateTime.MinValue;
        CleanupViewFolder(TimeSpan.Zero);
        await WipeCacheAsync();
    }
}
