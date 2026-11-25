using Orient.Contracts.Auth;
using Orient.Domain;

namespace Orient.Mobile.Core;

public sealed record NearestLocation(ReportingLocationDto Location, double DistanceMeters, bool InsideRadius);

public static class LocationMath
{
    /// <summary>Nearest reporting location to the fix; null when the list is empty.</summary>
    public static NearestLocation? Nearest(double lat, double lon, IEnumerable<ReportingLocationDto> locations, int defaultRadius)
    {
        NearestLocation? best = null;
        foreach (var l in locations)
        {
            var d = GeoMath.DistanceMeters(lat, lon, l.Latitude, l.Longitude);
            if (best == null || d < best.DistanceMeters)
                best = new NearestLocation(l, d, d <= (l.RadiusMeters > 0 ? l.RadiusMeters : defaultRadius));
        }
        return best;
    }
}
