using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using SQLite;

namespace Orient.Mobile.Data;

/// <summary>
/// SQLCipher-encrypted SQLite database (sqlite-net-sqlcipher). The raw 256-bit key comes from SecureStorage
/// (Android Keystore-backed) and is passed as a byte[] so SQLCipher uses it directly (no passphrase KDF).
/// </summary>
public sealed class LocalDatabase
{
    public const string FileName = "orient_fieldforce.db3";

    private readonly SecureKeyStore _keys;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private SQLiteAsyncConnection? _conn;

    public LocalDatabase(SecureKeyStore keys) => _keys = keys;

    public static string DatabasePath => Path.Combine(FileSystem.AppDataDirectory, FileName);

    public async Task<SQLiteAsyncConnection> GetAsync()
    {
        if (_conn != null) return _conn;
        await _initLock.WaitAsync();
        try
        {
            if (_conn != null) return _conn;
            var key = await _keys.GetDatabaseKeyAsync();
            var cs = new SQLiteConnectionString(DatabasePath,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache | SQLiteOpenFlags.FullMutex,
                storeDateTimeAsTicks: true, key: key);
            var conn = new SQLiteAsyncConnection(cs);
            await conn.EnableWriteAheadLoggingAsync();
            await conn.CreateTablesAsync(CreateFlags.None,
                typeof(LocalSession), typeof(LocalSetting), typeof(LocalCompanyProfile), typeof(OutboxItem),
                typeof(LocalEvidence), typeof(LocalGpsPoint), typeof(LocalDutySession));
            await conn.CreateTablesAsync(CreateFlags.None,
                typeof(LocalVisit), typeof(LocalAssignment), typeof(LocalFuel), typeof(LocalAttendance),
                typeof(LocalVehicle), typeof(LocalMasters), typeof(SyncLog));
            await conn.CreateTablesAsync(CreateFlags.None, typeof(LocalNotification), typeof(LocalState));
            await conn.CreateTablesAsync(CreateFlags.None,
                typeof(LocalAccessSnapshot), typeof(LocalLeave), typeof(LocalLeaveAttachment), typeof(LocalBroadcast), typeof(LocalSecurityEvent));
            await RecoverInterruptedUploadsAsync(conn);
            _conn = conn;
            return conn;
        }
        finally { _initLock.Release(); }
    }

    /// <summary>App was killed mid-upload: Uploading rows go back to PendingUpload (never lost).</summary>
    private static async Task RecoverInterruptedUploadsAsync(SQLiteAsyncConnection conn)
    {
        var stuck = await conn.Table<OutboxItem>().Where(o => o.Status == SyncStatus.Uploading).ToListAsync();
        foreach (var item in stuck)
        {
            item.Status = OutboxStateMachine.RecoverAfterRestart(item.Status);
            item.NextAttemptUtc = DateTime.UtcNow;
            await conn.UpdateAsync(item);
        }
    }

    public async Task<string?> GetStateAsync(string key)
    {
        var db = await GetAsync();
        return (await db.FindAsync<LocalState>(key))?.Value;
    }

    public async Task SetStateAsync(string key, string value)
    {
        var db = await GetAsync();
        await db.InsertOrReplaceAsync(new LocalState { Key = key, Value = value });
    }

    public async Task<DateTime?> GetStateTimeAsync(string key)
    {
        var s = await GetStateAsync(key);
        return long.TryParse(s, out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }

    public Task SetStateTimeAsync(string key, DateTime utc) => SetStateAsync(key, utc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static long DatabaseSizeBytes()
    {
        long total = 0;
        foreach (var f in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
            if (File.Exists(f)) total += new FileInfo(f).Length;
        return total;
    }
}

public static class StateKeys
{
    public const string LastSuccessfulSyncUtc = "sync.last_success_utc";
    public const string LastSyncError = "sync.last_error";
    public const string LastStatusPollUtc = "sync.last_status_poll_utc";
    public const string LastHeartbeatUtc = "sync.last_heartbeat_utc";
    public const string LastUpdateCheckUtc = "update.last_check_utc";
    public const string DisclosureAccepted = "onboarding.location_disclosure_accepted";
    public const string UnlockSetupDone = "onboarding.unlock_setup_done";
    public const string Language = "ui.language";
    public const string SettingsVersion = "settings.version";
    public const string PendingMandatoryUpdate = "update.mandatory_json";
    public const string InboxSinceUtc = "broadcast.inbox_since_utc";
    public const string DeviceIndicatorFingerprint = "security.device_indicator_fp";
    public const string DeviceIndicatorCheckedUtc = "security.device_indicator_checked_utc";
}
