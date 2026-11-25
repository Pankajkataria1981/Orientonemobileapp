using Android.Content;
using Android.Gms.Common;
using Android.Gms.Location;
using Android.Locations;
using Android.OS;
using Android.Runtime;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Services;
using AContext = Android.App.Application;
using ALocation = Android.Locations.Location;

namespace Orient.Mobile.Droid;

/// <summary>
/// One-shot fixes via FusedLocationProviderClient (Google Play services) with a LocationManager fallback.
/// Returns null if no fix arrives within the timeout — coordinates are never invented.
/// </summary>
public sealed class AndroidLocationService : ILocationService
{
    private readonly ILogger<AndroidLocationService> _log;

    public AndroidLocationService(ILogger<AndroidLocationService> log) => _log = log;

    public static bool PlayServicesAvailable(Context ctx) =>
        GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(ctx) == ConnectionResult.Success;

    public bool IsLocationEnabled()
    {
        var lm = (LocationManager?)AContext.Context.GetSystemService(Context.LocationService);
        if (lm == null) return false;
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) return lm.IsLocationEnabled;
        return lm.IsProviderEnabled(LocationManager.GpsProvider) || lm.IsProviderEnabled(LocationManager.NetworkProvider);
    }

    public async Task<GeoFix?> GetCurrentFixAsync(TimeSpan timeout, CancellationToken ct)
    {
        var ctx = AContext.Context;
        if (AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.AccessFineLocation) != Android.Content.PM.Permission.Granted
            && AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.AccessCoarseLocation) != Android.Content.PM.Permission.Granted)
            return null;
        try
        {
            if (PlayServicesAvailable(ctx)) return await FusedAsync(ctx, timeout, ct);
        }
        catch (Exception ex) when (ex is not System.OperationCanceledException)
        {
            _log.LogWarning("Fused location failed, falling back: {Err}", ex.Message);
        }
        return await LocationManagerAsync(ctx, timeout, ct);
    }

    private static async Task<GeoFix?> FusedAsync(Context ctx, TimeSpan timeout, CancellationToken ct)
    {
        var client = LocationServices.GetFusedLocationProviderClient(ctx);
        var cts = new Android.Gms.Tasks.CancellationTokenSource();
        using var reg = ct.Register(() => cts.Cancel());
        var request = new CurrentLocationRequest.Builder()
            .SetPriority(Priority.PriorityHighAccuracy)
            .SetDurationMillis((long)timeout.TotalMilliseconds)
            .SetMaxUpdateAgeMillis(10_000) // accept a fix at most 10 s old
            .Build();
        var result = await client.GetCurrentLocation(request, cts.Token).AsTask();
        var loc = result as ALocation ?? result?.JavaCast<ALocation>();
        return loc?.ToGeoFix("fused");
    }

    private static async Task<GeoFix?> LocationManagerAsync(Context ctx, TimeSpan timeout, CancellationToken ct)
    {
        var lm = (LocationManager?)ctx.GetSystemService(Context.LocationService);
        if (lm == null) return null;
        var provider = lm.IsProviderEnabled(LocationManager.GpsProvider) ? LocationManager.GpsProvider
            : lm.IsProviderEnabled(LocationManager.NetworkProvider) ? LocationManager.NetworkProvider : null;
        if (provider == null) return null;

        var tcs = new TaskCompletionSource<ALocation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new OneShotListener(tcs);
        lm.RequestLocationUpdates(provider, 1000, 0, listener, Looper.MainLooper);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(null));
            var loc = await tcs.Task;
            ct.ThrowIfCancellationRequested();
            return loc?.ToGeoFix(provider);
        }
        finally
        {
            lm.RemoveUpdates(listener);
        }
    }

    private sealed class OneShotListener : Java.Lang.Object, Android.Locations.ILocationListener
    {
        private readonly TaskCompletionSource<ALocation?> _tcs;
        public OneShotListener(TaskCompletionSource<ALocation?> tcs) => _tcs = tcs;
        public void OnLocationChanged(ALocation location) => _tcs.TrySetResult(location);
        public void OnProviderDisabled(string provider) { }
        public void OnProviderEnabled(string provider) { }
        public void OnStatusChanged(string? provider, Availability status, Bundle? extras) { }
    }
}
