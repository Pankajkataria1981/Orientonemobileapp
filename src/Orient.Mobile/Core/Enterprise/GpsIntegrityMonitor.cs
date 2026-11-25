using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>
/// Location state as observed by the tracking service while on duty. Coordinates are only present when a real fix exists.
/// </summary>
public sealed record LocationStateObservation(
    bool FinePermission,
    bool BackgroundPermission,
    bool LocationServicesOn,
    bool BackgroundRestricted,
    bool FixRecent,
    double? LastAccuracyMeters = null,
    double? Latitude = null,
    double? Longitude = null);

/// <summary>A GPS integrity event to record (Orient.Domain.GpsIntegrityEventTypes). IsLoss = location no longer available.</summary>
public sealed record GpsIntegrityChange(
    string EventType,
    GpsIntegrityCause Cause,
    bool IsLoss,
    string? ReasonCodes = null,
    double? Latitude = null,
    double? Longitude = null,
    double? AccuracyMeters = null);

/// <summary>
/// Pure state machine for device-reported GPS integrity (design §3). Distinguishes permission revoked/denied
/// (cause UserPermission), location services off (DeviceSetting), background restriction (BackgroundRestriction) and
/// "no fix" (cause Unknown — signal loss is never claimed because the app cannot prove it). Each condition is reported
/// once on transition; LocationRestored when fixes arrive again. Never invents coordinates.
/// </summary>
public sealed class GpsIntegrityMonitor
{
    private LocationStateObservation? _prev;
    private string? _loss;
    private bool _lowAccuracyReported;

    public bool LocationLost => _loss != null;

    public void Reset()
    {
        _prev = null;
        _loss = null;
        _lowAccuracyReported = false;
    }

    public IReadOnlyList<GpsIntegrityChange> Observe(LocationStateObservation o, double accuracyThresholdMeters)
    {
        var list = new List<GpsIntegrityChange>();
        if (_prev == null)
        {
            if (!o.FinePermission) list.Add(new(GpsIntegrityEventTypes.PermissionDenied, GpsIntegrityCause.UserPermission, true, "FineLocation"));
            if (o.BackgroundRestricted) list.Add(new(GpsIntegrityEventTypes.BackgroundRestricted, GpsIntegrityCause.BackgroundRestriction, false));
        }
        else
        {
            if (_prev.FinePermission && !o.FinePermission)
                list.Add(new(GpsIntegrityEventTypes.PermissionRevoked, GpsIntegrityCause.UserPermission, true, "FineLocation"));
            if (_prev.BackgroundPermission && !o.BackgroundPermission && o.FinePermission)
                list.Add(new(GpsIntegrityEventTypes.PermissionRevoked, GpsIntegrityCause.UserPermission, false, "BackgroundLocation"));
            if (!_prev.BackgroundRestricted && o.BackgroundRestricted)
                list.Add(new(GpsIntegrityEventTypes.BackgroundRestricted, GpsIntegrityCause.BackgroundRestriction, false));
        }

        var lossNow = !o.FinePermission ? "permission" : !o.LocationServicesOn ? "services" : !o.FixRecent ? "nofix" : null;
        if (lossNow != _loss)
        {
            switch (lossNow)
            {
                case "services":
                    list.Add(new(GpsIntegrityEventTypes.LocationServiceOff, GpsIntegrityCause.DeviceSetting, true));
                    break;
                case "nofix":
                    list.Add(new(GpsIntegrityEventTypes.FixUnavailable, GpsIntegrityCause.Unknown, true,
                        o.BackgroundRestricted ? GpsIntegrityEventTypes.BackgroundRestricted : null));
                    break;
                case null:
                    list.Add(new(GpsIntegrityEventTypes.LocationRestored, GpsIntegrityCause.Unknown, false, null,
                        o.Latitude, o.Longitude, o.LastAccuracyMeters));
                    break;
                // "permission": already reported as PermissionDenied / PermissionRevoked above.
            }
        }
        _loss = lossNow;

        if (lossNow == null && o.LastAccuracyMeters is double acc && accuracyThresholdMeters > 0)
        {
            if (acc > accuracyThresholdMeters && !_lowAccuracyReported)
            {
                _lowAccuracyReported = true;
                list.Add(new(GpsIntegrityEventTypes.AccuracyLow, GpsIntegrityCause.Unknown, false, null, o.Latitude, o.Longitude, acc));
            }
            else if (acc <= accuracyThresholdMeters) _lowAccuracyReported = false;
        }

        _prev = o;
        return list;
    }
}
