using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services;

public sealed record LoginOutcome(bool Success, bool MustChangePassword, string? Message, LoginResultCode? Result = null, bool Offline = false);

/// <summary>
/// Sign-in, password change, offline unlock (PBKDF2 verifier / PIN / BiometricPrompt) and logout (ARCHITECTURE §7).
/// Offline unlock is only possible while now &lt; OfflineUntilUtc granted at the last online login.
/// </summary>
public sealed class SessionService
{
    public const int MaxOfflineUnlockAttempts = 5;

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly AuthTokenStore _tokens;
    private readonly SecureKeyStore _keys;
    private readonly IDeviceInfoProvider _deviceInfo;
    private readonly IBiometricService _biometric;
    private readonly ILogger<SessionService> _log;
    private readonly Enterprise.SecurityEventService _audit;
    private LocalSession? _session;

    public event EventHandler? SignedIn;
    /// <summary>Raised when the session ends (logout, device revoked, refresh rejected). Arg = reason code.</summary>
    public event EventHandler<string>? SignedOut;

    public SessionService(LocalDatabase db, ApiClient api, AuthTokenStore tokens, SecureKeyStore keys,
        IDeviceInfoProvider deviceInfo, IBiometricService biometric, Enterprise.SecurityEventService audit, ILogger<SessionService> log)
    {
        _audit = audit;
        _db = db;
        _api = api;
        _tokens = tokens;
        _keys = keys;
        _deviceInfo = deviceInfo;
        _biometric = biometric;
        _log = log;
        _api.SessionInvalidated += async (_, code) =>
        {
            if (code == ErrorCodes.DeviceRevoked)
            {
                IsUnlocked = false;
                await ReloadAsync();
                SignedOut?.Invoke(this, code);
            }
            else
            {
                // Online session over (refresh rejected). Data keeps queueing; user must sign in online to upload.
                await ReloadAsync();
                OnlineSessionExpired = true;
            }
        };
    }

    public bool IsUnlocked { get; private set; }
    /// <summary>The refresh token was rejected; uploads pause until the employee signs in online again.</summary>
    public bool OnlineSessionExpired { get; private set; }
    public LocalSession? Session => _session;
    public EmployeeProfileDto? Profile { get; private set; }
    public int EmployeeId => _session?.EmployeeId ?? 0;

    public async Task ReloadAsync()
    {
        var conn = await _db.GetAsync();
        _session = await conn.FindAsync<LocalSession>(1);
        Profile = _session == null ? null : SafeProfile(_session.ProfileJson);
        await _tokens.EnsureLoadedAsync();
        await PersistClockAnchorAsync(conn);
    }

    // ------------------------------------------------------------------ trusted clock (security review L-09)

    private static ClockAnchor AnchorOf(LocalSession s) => new(s.ClockAnchorServerUtc, s.ClockAnchorElapsedMs, s.ClockAnchorBootId,
        s.ClockHighWaterUtc > DateTime.MinValue ? s.ClockHighWaterUtc : s.LastOnlineLoginUtc);

    private static void Apply(LocalSession s, ClockAnchor a)
    {
        s.ClockAnchorServerUtc = a.ServerUtc;
        s.ClockAnchorElapsedMs = a.ElapsedMs;
        s.ClockAnchorBootId = a.BootId;
        s.ClockHighWaterUtc = a.HighWaterUtc;
    }

    /// <summary>Current time as far as it can be trusted; null when the phone clock was moved back since the last trusted time.</summary>
    public DateTime? TrustedUtcNow => _session == null ? null
        : TrustedClock.Evaluate(AnchorOf(_session), DateTime.UtcNow, PlatformClock.ElapsedMs, PlatformClock.BootId).Now;

    /// <summary>The phone clock is behind the last trusted time: offline unlock stays closed until an online sign-in.</summary>
    public bool ClockMovedBack => _session != null && !string.IsNullOrEmpty(_session.EmployeeCode) && TrustedUtcNow is null;

    /// <summary>Stores a new anchor after a reboot and advances the high-water mark (at most once a minute).</summary>
    private async Task PersistClockAnchorAsync(SQLite.SQLiteAsyncConnection conn)
    {
        if (_session == null || string.IsNullOrEmpty(_session.EmployeeCode)) return;
        var current = AnchorOf(_session);
        var (now, next) = TrustedClock.Evaluate(current, DateTime.UtcNow, PlatformClock.ElapsedMs, PlatformClock.BootId);
        if (now is null) return;
        var reanchored = next.ServerUtc != current.ServerUtc || next.BootId != current.BootId || next.ElapsedMs != current.ElapsedMs;
        if (!reanchored && next.HighWaterUtc - _session.ClockHighWaterUtc < TimeSpan.FromMinutes(1)) return;
        Apply(_session, next);
        await conn.UpdateAsync(_session);
    }

    /// <summary>A previous online login exists on this device (any unlock path may be offered).</summary>
    public bool HasStoredSession => _session != null && !string.IsNullOrEmpty(_session.EmployeeCode)
        && (OfflineWindowOpen || _tokens.HasRefreshToken);

    public bool OfflineWindowOpen => _session != null && TrustedUtcNow is { } now && OfflineUnlockVerifier.IsOfflineWindowOpen(_session.OfflineUntilUtc, now);
    public bool CanUseBiometric => _session is { BiometricEnabled: true } && OfflineWindowOpen && _biometric.IsAvailable();
    public bool CanUsePin => !string.IsNullOrEmpty(_session?.PinVerifier) && OfflineWindowOpen;
    public bool OfflineAttemptsExhausted => _session != null && _session.FailedUnlockAttempts >= MaxOfflineUnlockAttempts;

    // ------------------------------------------------------------------ online login

    public async Task<LoginOutcome> LoginAsync(string employeeCode, string password, CancellationToken ct)
    {
        employeeCode = employeeCode.Trim().ToUpperInvariant();
        await ReloadAsync();
        var conn = await _db.GetAsync();

        // Never let another employee's token upload this device's pending data.
        if (_session != null && !string.IsNullOrEmpty(_session.EmployeeCode)
            && !string.Equals(_session.EmployeeCode, employeeCode, StringComparison.OrdinalIgnoreCase))
        {
            var pending = await conn.Table<OutboxItem>().Where(o => o.Status != SyncStatus.ReceivedByServer && o.Status != SyncStatus.UnderVerification
                && o.Status != SyncStatus.Verified && o.Status != SyncStatus.Flagged && o.Status != SyncStatus.Rejected).CountAsync();
            var pendingGps = await conn.Table<LocalGpsPoint>().Where(g => !g.Synced).CountAsync();
            var pendingEvents = await conn.Table<LocalSecurityEvent>().Where(e => e.Status == Orient.Mobile.Core.Enterprise.QueuedEventStatus.Pending).CountAsync();
            if (pending + pendingGps + pendingEvents > 0)
                return new LoginOutcome(false, false, LocalizationManager.F("Login_OtherUserPending", _session.EmployeeCode));
        }

        var deviceId = await _keys.GetDeviceIdAsync();
        var request = new LoginRequest { EmployeeCode = employeeCode, Password = password, Device = _deviceInfo.Build(deviceId) };
        LoginResponse resp;
        try
        {
            resp = await _api.PostAsync<LoginRequest, LoginResponse>(ApiRoutes.Auth.Login, request, auth: false, ct: ct);
        }
        catch (ApiException ex) when (ex.IsTransient || ex.Kind == ApiErrorKind.Certificate)
        {
            // Offline: allow unlock of the SAME employee with the verifier if the offline window is open.
            if (_session != null && string.Equals(_session.EmployeeCode, employeeCode, StringComparison.OrdinalIgnoreCase))
            {
                var offline = await UnlockWithPasswordOfflineAsync(password);
                if (offline.Success) return offline;
                return offline with { Message = offline.Message ?? LocalizationManager.T("Err_Network") };
            }
            _log.LogWarning(ex, "First sign-in could not reach {Host}", _api.ServerHost);
            return new LoginOutcome(false, false, ex.Kind == ApiErrorKind.Certificate ? LocalizationManager.T("Err_Certificate") : ServerUnreachableMessage(ex));
        }
        catch (ApiException ex)
        {
            return new LoginOutcome(false, false, MapLoginError(ex.Code, ex.Message));
        }

        if (resp.Result is not (LoginResultCode.Success or LoginResultCode.MustChangePassword or LoginResultCode.PasswordExpired)
            || string.IsNullOrEmpty(resp.AccessToken))
            return new LoginOutcome(false, false, resp.Message ?? MapLoginResult(resp.Result), resp.Result);

        // If a different employee signs in (no pending data), start a clean local profile.
        if (_session != null && !string.Equals(_session.EmployeeCode, employeeCode, StringComparison.OrdinalIgnoreCase))
            await ClearEmployeeDataAsync();

        var s = await conn.FindAsync<LocalSession>(1) ?? new LocalSession { Id = 1 };
        s.EmployeeId = resp.Employee?.EmployeeId ?? s.EmployeeId;
        s.EmployeeCode = resp.Employee?.EmployeeCode ?? employeeCode;
        s.ProfileJson = JsonSerializer.Serialize(resp.Employee ?? new EmployeeProfileDto { EmployeeCode = employeeCode }, ApiClient.Json);
        s.OfflineUntilUtc = resp.OfflineUntilUtc;
        s.PasswordVerifier = OfflineUnlockVerifier.Create(password);
        s.MustChangePassword = resp.MustChangePassword || resp.Result is LoginResultCode.MustChangePassword or LoginResultCode.PasswordExpired;
        s.FailedUnlockAttempts = 0;
        s.DeviceStatus = resp.DeviceStatus;
        s.LastOnlineLoginUtc = DateTime.UtcNow;
        if (resp.ServerTimeUtc > DateTime.MinValue)
        {
            s.ServerClockOffsetSeconds = (resp.ServerTimeUtc - DateTime.UtcNow).TotalSeconds;
            s.ServerClockOffsetCheckedUtc = DateTime.UtcNow;
            Apply(s, TrustedClock.FromServer(resp.ServerTimeUtc, PlatformClock.ElapsedMs, PlatformClock.BootId, AnchorOf(s)));
        }
        await conn.InsertOrReplaceAsync(s);
        await _tokens.SaveAsync(resp);
        await ReloadAsync();
        IsUnlocked = true;
        OnlineSessionExpired = false;

        var lang = Profile?.PreferredLanguage;
        if (!Preferences.Default.ContainsKey("orient.ui_language") && lang != null && LocalizationManager.Supported.Contains(lang))
            LocalizationManager.Instance.SetLanguage(lang);

        if (!s.MustChangePassword) SignedIn?.Invoke(this, EventArgs.Empty);
        return new LoginOutcome(true, s.MustChangePassword, resp.DeviceStatus == DeviceStatus.PendingApproval ? LocalizationManager.T("Login_DevicePending") : resp.Message, resp.Result);
    }

    public async Task<(bool Ok, string? Message)> ChangePasswordAsync(string current, string next, CancellationToken ct)
    {
        try
        {
            await _api.PostAsync(ApiRoutes.Auth.ChangePassword, new ChangePasswordRequest { CurrentPassword = current, NewPassword = next }, ct: ct);
        }
        catch (ApiException ex)
        {
            return (false, ex.IsTransient ? LocalizationManager.T("Err_Network") : ex.Code == ErrorCodes.PasswordPolicy
                ? LocalizationManager.T("Err_PasswordPolicy") + (string.IsNullOrEmpty(ex.Message) ? "" : "\n" + ex.Message)
                : MapLoginError(ex.Code, ex.Message));
        }
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s != null)
        {
            s.PasswordVerifier = OfflineUnlockVerifier.Create(next);
            s.MustChangePassword = false;
            await conn.UpdateAsync(s);
        }
        // The server cleared MustChangePassword, but change-password returns 204 (no token) so our access token is
        // still the restricted one. Swap it for a full-permission token now, so queued uploads sync without a manual
        // re-login. A failed refresh (e.g. offline) is non-fatal: the password change stands and a later sign-in recovers.
        try { await _api.ForceTokenRefreshAsync(ct); }
        catch (ApiException ex) { _log.LogWarning(ex, "Token refresh after password change failed; a re-login may be needed"); }
        await ReloadAsync();
        SignedIn?.Invoke(this, EventArgs.Empty);
        return (true, null);
    }

    public async Task<(bool Ok, string? Message)> ForgotPasswordAsync(string employeeCode, string? mobile, CancellationToken ct)
    {
        try
        {
            await _api.PostAsync(ApiRoutes.Auth.ForgotPassword, new ForgotPasswordRequest
            {
                EmployeeCode = employeeCode.Trim().ToUpperInvariant(),
                RegisteredMobile = string.IsNullOrWhiteSpace(mobile) ? null : mobile.Trim(),
                DeviceId = await _keys.GetDeviceIdAsync()
            }, auth: false, ct: ct);
            return (true, LocalizationManager.T("Login_ForgotSent"));
        }
        catch (ApiException ex)
        {
            return (false, ex.IsTransient ? LocalizationManager.T("Err_Network") : ex.Message);
        }
    }

    /// <summary>
    /// Says WHAT failed (server name not found / connection blocked / no answer / server error) instead of a generic
    /// "needs internet": on office Wi-Fi the usual causes are DNS or a blocked port, not missing internet.
    /// The technical detail is the OS's own text, shown so IT can act on it; nothing is guessed.
    /// </summary>
    private string ServerUnreachableMessage(ApiException ex)
    {
        var chain = new List<string>();
        for (Exception? e = ex.InnerException; e != null && chain.Count < 4; e = e.InnerException)
            if (!string.IsNullOrWhiteSpace(e.Message)) chain.Add(e.Message.Trim());
        var text = string.Join(" | ", chain);
        var reqError = (ex.InnerException as HttpRequestException)?.HttpRequestError;

        string reasonKey;
        if (ex.Kind is ApiErrorKind.Server or ApiErrorKind.DatabaseUnavailable or ApiErrorKind.RateLimited) reasonKey = "Err_Reach_Server";
        else if (ex.Kind == ApiErrorKind.Timeout) reasonKey = "Err_Reach_Timeout";
        else if (reqError == HttpRequestError.NameResolutionError
                 || text.Contains("resolve host", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("UnknownHost", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("No address associated", StringComparison.OrdinalIgnoreCase)) reasonKey = "Err_Reach_Dns";
        else if (reqError == HttpRequestError.ConnectionError
                 || text.Contains("refused", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("failed to connect", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("unreachable", StringComparison.OrdinalIgnoreCase)) reasonKey = "Err_Reach_Blocked";
        else reasonKey = "Err_Reach_Other";

        var detail = ex.Kind == ApiErrorKind.Network && text.Length > 0 ? text : ex.Message;
        if (detail.Length > 200) detail = detail[..200];
        return LocalizationManager.F("Err_NetworkFirstLogin", _api.ServerHost, LocalizationManager.T(reasonKey), detail);
    }

    // ------------------------------------------------------------------ offline unlock

    public async Task<LoginOutcome> UnlockWithPasswordOfflineAsync(string password)
    {
        await ReloadAsync();
        if (_session == null) return new LoginOutcome(false, false, LocalizationManager.T("Err_FirstLoginOffline"));
        if (ClockMovedBack) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_ClockChanged"));
        if (!OfflineWindowOpen) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_WindowExpired"));
        if (OfflineAttemptsExhausted) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_TooManyAttempts"));
        var ok = OfflineUnlockVerifier.Verify(password, _session.PasswordVerifier);
        await RecordAttemptAsync(ok);
        if (!ok) return new LoginOutcome(false, false, LocalizationManager.T("Err_InvalidCredentials"));
        return Unlocked();
    }

    public async Task<LoginOutcome> UnlockWithPinAsync(string pin)
    {
        await ReloadAsync();
        if (ClockMovedBack) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_ClockChanged"));
        if (!CanUsePin) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_WindowExpired"));
        if (OfflineAttemptsExhausted) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_TooManyAttempts"));
        var ok = OfflineUnlockVerifier.Verify(pin, _session!.PinVerifier);
        await RecordAttemptAsync(ok);
        return ok ? Unlocked() : new LoginOutcome(false, false, LocalizationManager.T("Unlock_WrongPin"));
    }

    public async Task<LoginOutcome> UnlockWithBiometricAsync(CancellationToken ct)
    {
        await ReloadAsync();
        if (ClockMovedBack) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_ClockChanged"));
        if (!CanUseBiometric) return new LoginOutcome(false, false, LocalizationManager.T("Unlock_WindowExpired"));
        var r = await _biometric.AuthenticateAsync(LocalizationManager.T("Unlock_BiometricTitle"), _session!.EmployeeCode, LocalizationManager.T("Common_Cancel"), ct);
        return r == BiometricOutcome.Success ? Unlocked() : new LoginOutcome(false, false, r == BiometricOutcome.Cancelled ? null : LocalizationManager.T("Unlock_BiometricFailed"));
    }

    private LoginOutcome Unlocked()
    {
        IsUnlocked = true;
        _ = _audit.AuditAsync(PermissionModules.App, "OfflineUnlock", category: AuditEventCategory.Security);
        SignedIn?.Invoke(this, EventArgs.Empty);
        return new LoginOutcome(true, _session?.MustChangePassword ?? false, null, Offline: true);
    }

    /// <summary>The employee set a quick-unlock PIN on this phone.</summary>
    public bool HasPin => !string.IsNullOrEmpty(_session?.PinVerifier);

    /// <summary>
    /// Re-confirms the signed-in employee (app PIN, else password) without changing the unlock state — used before
    /// sensitive screens on phones without a secure lock screen. Nothing is stored.
    /// </summary>
    public bool VerifyLocalSecret(string secret)
    {
        if (_session == null || string.IsNullOrEmpty(secret)) return false;
        if (!string.IsNullOrEmpty(_session.PinVerifier) && OfflineUnlockVerifier.Verify(secret, _session.PinVerifier)) return true;
        return OfflineUnlockVerifier.Verify(secret, _session.PasswordVerifier);
    }

    private async Task RecordAttemptAsync(bool ok)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s == null) return;
        s.FailedUnlockAttempts = ok ? 0 : s.FailedUnlockAttempts + 1;
        await conn.UpdateAsync(s);
        _session = s;
    }

    public async Task SetPinAsync(string? pin)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s == null) return;
        s.PinVerifier = string.IsNullOrEmpty(pin) ? null : OfflineUnlockVerifier.Create(pin);
        await conn.UpdateAsync(s);
        _session = s;
    }

    public async Task SetBiometricAsync(bool enabled)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s == null) return;
        s.BiometricEnabled = enabled && _biometric.IsAvailable();
        await conn.UpdateAsync(s);
        _session = s;
    }

    public bool BiometricHardwareAvailable => _biometric.IsAvailable();

    // ------------------------------------------------------------------ logout

    /// <summary>Server logout (best effort) + local token and offline-grant wipe. Pending uploads are NEVER deleted.</summary>
    public async Task LogoutAsync(CancellationToken ct)
    {
        try
        {
            await _api.PostAsync(ApiRoutes.Auth.Logout, new LogoutRequest { RefreshToken = _tokens.RefreshToken, DeviceId = await _keys.GetDeviceIdAsync() }, ct: ct);
        }
        catch (ApiException ex)
        {
            _log.LogInformation("Logout call failed ({Kind}); clearing locally", ex.Kind);
        }
        await _tokens.WipeAsync(wipeOfflineGrant: true);
        IsUnlocked = false;
        await ReloadAsync();
        SignedOut?.Invoke(this, "Logout");
    }

    /// <summary>Called when the server forces logout (heartbeat ForceLogout) or the device is not approved.</summary>
    public async Task ForceSignOutAsync(string reason)
    {
        await _tokens.WipeAsync(wipeOfflineGrant: reason == ErrorCodes.DeviceRevoked);
        IsUnlocked = false;
        await ReloadAsync();
        SignedOut?.Invoke(this, reason);
    }

    public async Task UpdateServerClockAsync(DateTime serverUtc)
    {
        var conn = await _db.GetAsync();
        var s = await conn.FindAsync<LocalSession>(1);
        if (s == null) return;
        s.ServerClockOffsetSeconds = (serverUtc - DateTime.UtcNow).TotalSeconds;
        s.ServerClockOffsetCheckedUtc = DateTime.UtcNow;
        Apply(s, TrustedClock.FromServer(serverUtc, PlatformClock.ElapsedMs, PlatformClock.BootId, AnchorOf(s)));
        await conn.UpdateAsync(s);
        _session = s;
    }

    /// <summary>Removes cached data of a previous employee (only called when nothing is pending).</summary>
    private async Task ClearEmployeeDataAsync()
    {
        var conn = await _db.GetAsync();
        await conn.RunInTransactionAsync(tx =>
        {
            tx.DeleteAll<LocalVisit>();
            tx.DeleteAll<LocalAssignment>();
            tx.DeleteAll<LocalFuel>();
            tx.DeleteAll<LocalAttendance>();
            tx.DeleteAll<LocalVehicle>();
            tx.DeleteAll<LocalNotification>();
            tx.DeleteAll<LocalSetting>();
            // Enterprise caches of the previous employee (nothing of theirs is pending at this point).
            tx.DeleteAll<LocalAccessSnapshot>();
            tx.DeleteAll<LocalLeave>();
            tx.DeleteAll<LocalBroadcast>();
            tx.Execute("DELETE FROM LocalMasters WHERE Name LIKE 'leave.%' OR Name LIKE 'salary.%'");
            tx.Execute("DELETE FROM LocalState WHERE Key = ?", StateKeys.InboxSinceUtc);
            tx.Execute("DELETE FROM LocalSecurityEvent WHERE Status = ?", (int)Orient.Mobile.Core.Enterprise.QueuedEventStatus.Synced);
        });
    }

    private static EmployeeProfileDto? SafeProfile(string json)
    {
        try { return JsonSerializer.Deserialize<EmployeeProfileDto>(json, ApiClient.Json); }
        catch (JsonException) { return null; }
    }

    private static string MapLoginResult(LoginResultCode code) => code switch
    {
        LoginResultCode.InvalidCredentials => LocalizationManager.T("Err_InvalidCredentials"),
        LoginResultCode.AccountLocked => LocalizationManager.T("Err_AccountLocked"),
        LoginResultCode.AccountInactive => LocalizationManager.T("Err_AccountInactive"),
        LoginResultCode.DeviceRevoked => LocalizationManager.T("Err_DeviceRevoked"),
        LoginResultCode.DevicePendingApproval => LocalizationManager.T("Login_DevicePending"),
        LoginResultCode.DeviceLimitReached => LocalizationManager.T("Err_DeviceLimit"),
        _ => LocalizationManager.T("Err_Generic")
    };

    private static string MapLoginError(string? code, string message) => code switch
    {
        ErrorCodes.InvalidCredentials => LocalizationManager.T("Err_InvalidCredentials"),
        ErrorCodes.AccountLocked => LocalizationManager.T("Err_AccountLocked"),
        ErrorCodes.AccountInactive => LocalizationManager.T("Err_AccountInactive"),
        ErrorCodes.DeviceRevoked => LocalizationManager.T("Err_DeviceRevoked"),
        ErrorCodes.DevicePending => LocalizationManager.T("Login_DevicePending"),
        ErrorCodes.DeviceLimit => LocalizationManager.T("Err_DeviceLimit"),
        ErrorCodes.RateLimited => LocalizationManager.T("Err_RateLimited"),
        _ => string.IsNullOrWhiteSpace(message) ? LocalizationManager.T("Err_Generic") : message
    };
}
