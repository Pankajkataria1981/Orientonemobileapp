using Android.Gms.Tasks;
using Android.Locations;
using Orient.Contracts;

namespace Orient.Mobile.Droid;

internal static class GmsTaskExtensions
{
    /// <summary>Awaits a Google Play services Task.</summary>
    public static System.Threading.Tasks.Task<Java.Lang.Object?> AsTask(this Android.Gms.Tasks.Task task)
    {
        var tcs = new TaskCompletionSource<Java.Lang.Object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        task.AddOnCompleteListener(new CompleteListener(tcs));
        return tcs.Task;
    }

    private sealed class CompleteListener : Java.Lang.Object, IOnCompleteListener
    {
        private readonly TaskCompletionSource<Java.Lang.Object?> _tcs;
        public CompleteListener(TaskCompletionSource<Java.Lang.Object?> tcs) => _tcs = tcs;

        public void OnComplete(Android.Gms.Tasks.Task task)
        {
            if (task.IsCanceled) _tcs.TrySetCanceled();
            else if (task.IsSuccessful) _tcs.TrySetResult(task.Result);
            else _tcs.TrySetException((Exception?)task.Exception ?? new InvalidOperationException("Google Play services task failed"));
        }
    }
}

internal static class LocationConversions
{
    /// <summary>Converts an Android fix. IsMock uses Location.isMock (API 31+) or isFromMockProvider (older).</summary>
    public static GeoFix ToGeoFix(this Android.Locations.Location l, string? providerOverride = null)
    {
        bool isMock;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) isMock = l.Mock;
        else
        {
#pragma warning disable CA1422, CS0618
            isMock = l.IsFromMockProvider;
#pragma warning restore CA1422, CS0618
        }
        return new GeoFix
        {
            Latitude = l.Latitude,
            Longitude = l.Longitude,
            AccuracyMeters = l.HasAccuracy ? l.Accuracy : null,
            AltitudeMeters = l.HasAltitude ? l.Altitude : null,
            SpeedMps = l.HasSpeed ? l.Speed : null,
            HeadingDegrees = l.HasBearing ? l.Bearing : null,
            FixTimeUtc = DateTimeOffset.FromUnixTimeMilliseconds(l.Time).UtcDateTime,
            Provider = providerOverride ?? l.Provider,
            IsMock = isMock
        };
    }
}
