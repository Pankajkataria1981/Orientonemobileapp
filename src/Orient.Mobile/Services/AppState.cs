using CommunityToolkit.Mvvm.ComponentModel;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;

namespace Orient.Mobile.Services;

/// <summary>Observable app-wide status shown on the Home dashboard and Pending Uploads screen.</summary>
public sealed partial class AppState : ObservableObject
{
    private readonly LocalDatabase _db;

    public AppState(LocalDatabase db) => _db = db;

    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isSyncing;
    [ObservableProperty] private DateTime? _lastSuccessfulSyncUtc;
    [ObservableProperty] private string? _lastSyncError;
    [ObservableProperty] private int _pendingTransactions;
    [ObservableProperty] private int _pendingEvidence;
    [ObservableProperty] private int _pendingGpsPoints;
    [ObservableProperty] private int _failedTransactions;
    [ObservableProperty] private bool _dutyActive;
    [ObservableProperty] private Guid? _activeDutySessionId;
    [ObservableProperty] private DateTime? _dutyStartUtc;
    [ObservableProperty] private bool _trackingRunning;
    [ObservableProperty] private DateTime? _lastFixUtc;
    [ObservableProperty] private bool _gpsEnabled;
    [ObservableProperty] private bool _storageWarning;
    [ObservableProperty] private bool _mandatoryUpdatePending;

    public int PendingTotal => PendingTransactions + PendingGpsPoints;

    partial void OnPendingTransactionsChanged(int value) => OnPropertyChanged(nameof(PendingTotal));
    partial void OnPendingGpsPointsChanged(int value) => OnPropertyChanged(nameof(PendingTotal));

    public async Task RefreshAsync()
    {
        var conn = await _db.GetAsync();
        var items = await conn.Table<OutboxItem>().ToListAsync();
        var pending = items.Count(i => !OutboxStateMachine.IsServerConfirmed(i.Status));
        var failed = items.Count(i => i.Status == SyncStatus.UploadError);
        var ev = await conn.Table<LocalEvidence>().Where(e => !e.Uploaded).CountAsync();
        var gps = await conn.Table<LocalGpsPoint>().Where(g => !g.Synced && !g.Rejected).CountAsync();
        var duty = await conn.Table<LocalDutySession>().Where(d => d.Status == DutyStatus.Active).FirstOrDefaultAsync();
        var last = await _db.GetStateTimeAsync(StateKeys.LastSuccessfulSyncUtc);
        var err = await _db.GetStateAsync(StateKeys.LastSyncError);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            PendingTransactions = pending;
            FailedTransactions = failed;
            PendingEvidence = ev;
            PendingGpsPoints = gps;
            DutyActive = duty != null;
            ActiveDutySessionId = duty?.DutySessionId;
            DutyStartUtc = duty?.StartUtc;
            LastFixUtc = duty?.LastFixUtc ?? LastFixUtc;
            LastSuccessfulSyncUtc = last;
            LastSyncError = string.IsNullOrEmpty(err) ? null : err;
            IsOnline = Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
        });
    }
}
