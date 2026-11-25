using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>What the platform currently reports about the networks (Android ConnectivityManager / MAUI Connectivity).</summary>
/// <param name="InternetValidated">The OS validated real internet access (NET_CAPABILITY_VALIDATED); not the same as "a network exists".</param>
public sealed record NetworkObservation(bool Wifi, bool Cellular, bool InternetValidated, string? NetworkType);

/// <summary>A connectivity event to record (Orient.Domain.ConnectivityEventTypes) — never a claimed cause.</summary>
public sealed record ConnectivityChange(string EventType, string? NetworkType, bool InternetAvailable, string? Diagnostic);

/// <summary>
/// Pure state machine turning network observations and API outcomes into connectivity events (design §3).
/// The first observation only sets the baseline (the previous state is unknown, so nothing is claimed).
/// API failures and sync delays are throttled so a dead network does not flood the queue.
/// Display text for any loss is ConnectivityEventTypes.LossDisplayText — the app never says "data switched off".
/// </summary>
public sealed class ConnectivityTracker
{
    public static readonly TimeSpan ApiFailureThrottle = TimeSpan.FromMinutes(5);

    private NetworkObservation? _last;
    private readonly Dictionary<string, DateTime> _lastApiFailure = new(StringComparer.Ordinal);
    private bool _syncDelayedReported;

    public NetworkObservation? Current => _last;

    /// <summary>Forget the baseline (e.g. when a new duty starts).</summary>
    public void Reset()
    {
        _last = null;
        _lastApiFailure.Clear();
        _syncDelayedReported = false;
    }

    public IReadOnlyList<ConnectivityChange> Observe(NetworkObservation now)
    {
        var prev = _last;
        _last = now;
        if (prev == null) return Array.Empty<ConnectivityChange>();
        var list = new List<ConnectivityChange>();
        if (prev.Wifi && !now.Wifi) list.Add(new(ConnectivityEventTypes.WifiDisconnected, now.NetworkType, now.InternetValidated, null));
        if (!prev.Wifi && now.Wifi) list.Add(new(ConnectivityEventTypes.WifiConnected, now.NetworkType, now.InternetValidated, null));
        if (prev.Cellular && !now.Cellular) list.Add(new(ConnectivityEventTypes.MobileDataLost, now.NetworkType, now.InternetValidated, null));
        if (!prev.Cellular && now.Cellular) list.Add(new(ConnectivityEventTypes.MobileDataRestored, now.NetworkType, now.InternetValidated, null));
        if (prev.InternetValidated && !now.InternetValidated) list.Add(new(ConnectivityEventTypes.InternetUnavailable, now.NetworkType, false, null));
        if (!prev.InternetValidated && now.InternetValidated)
        {
            list.Add(new(ConnectivityEventTypes.InternetRestored, now.NetworkType, true, null));
            _lastApiFailure.Clear(); // a new failure after recovery is a new event
        }
        return list;
    }

    /// <summary>
    /// An API call failed. <paramref name="serverUnreachable"/> = no HTTP response at all (DNS/TCP/TLS/timeout) while the
    /// OS reports internet; otherwise the server answered with a 5xx/503. Throttled per event type.
    /// </summary>
    public ConnectivityChange? ApiFailure(bool serverUnreachable, string? diagnostic, DateTime utcNow)
    {
        var type = serverUnreachable ? ConnectivityEventTypes.ServerUnreachable : ConnectivityEventTypes.ApiConnectionFailed;
        if (_lastApiFailure.TryGetValue(type, out var last) && utcNow - last < ApiFailureThrottle) return null;
        _lastApiFailure[type] = utcNow;
        return new ConnectivityChange(type, _last?.NetworkType, _last?.InternetValidated ?? false, Truncate(diagnostic, 500));
    }

    /// <summary>A request reached the server again: the next failure is reported immediately.</summary>
    public void ApiSucceeded() => _lastApiFailure.Clear();

    /// <summary>
    /// SyncDelayed once when items are pending and the last successful sync is older than <paramref name="threshold"/>
    /// (never synced counts as delayed only when something is pending). Re-armed by <see cref="SyncSucceeded"/>.
    /// </summary>
    public ConnectivityChange? CheckSyncDelay(int pendingCount, DateTime? lastSuccessUtc, DateTime utcNow, TimeSpan threshold)
    {
        if (pendingCount <= 0 || _syncDelayedReported) return null;
        if (lastSuccessUtc is DateTime t && utcNow - t < threshold) return null;
        _syncDelayedReported = true;
        return new ConnectivityChange(ConnectivityEventTypes.SyncDelayed, _last?.NetworkType, _last?.InternetValidated ?? false,
            lastSuccessUtc is DateTime l ? $"Last successful sync {l:yyyy-MM-dd HH:mm} UTC" : "No successful sync yet");
    }

    public void SyncSucceeded() => _syncDelayedReported = false;

    /// <summary>Text to show the employee/admin for an event: losses never claim a cause.</summary>
    public static string DisplayText(string eventType) =>
        ConnectivityEventTypes.IsLoss(eventType) ? ConnectivityEventTypes.LossDisplayText : eventType;

    private static string? Truncate(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];
}
