namespace Orient.Domain;

/// <summary>Pure geographic helpers shared by server and mobile (no platform dependencies).</summary>
public static class GeoMath
{
    private const double EarthRadiusMeters = 6371008.8;

    /// <summary>Great-circle distance in metres (haversine).</summary>
    public static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double d) => d * Math.PI / 180.0;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
    }

    public static bool IsValidCoordinate(double lat, double lon) =>
        lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && !(lat == 0 && lon == 0);

    /// <summary>True when the point lies within radius (+ reported accuracy tolerance is NOT added; caller decides).</summary>
    public static bool InsideGeofence(double lat, double lon, double centerLat, double centerLon, double radiusMeters) =>
        DistanceMeters(lat, lon, centerLat, centerLon) <= radiusMeters;
}

/// <summary>Normalises Indian vehicle registration numbers, e.g. "dl 3c ab-1234" =&gt; "DL3CAB1234".</summary>
public static class VehicleNumber
{
    private static readonly System.Text.RegularExpressions.Regex Pattern =
        new(@"^([A-Z]{2})(\d{1,2})([A-Z]{0,3})(\d{1,4})$|^(\d{2})BH(\d{4})([A-Z]{1,2})$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var chars = raw.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    public static bool LooksValid(string? raw) => Pattern.IsMatch(Normalize(raw));
}

/// <summary>Fuel arithmetic shared by device pre-validation and server validation.</summary>
public static class FuelMath
{
    /// <summary>Returns true when |rate * quantity - amount| &lt;= tolerance.</summary>
    public static bool IsConsistent(decimal rate, decimal quantity, decimal amount, decimal tolerance, out decimal difference)
    {
        difference = Math.Round(rate * quantity - amount, 2);
        return Math.Abs(difference) <= tolerance;
    }

    public static string UnitFor(FuelType type) => type == FuelType.CNG ? "kg" : "L";

    /// <summary>The single-type bit for a <see cref="FuelType"/> (Petrol→Petrol, Diesel→Diesel, CNG→CNG).</summary>
    public static FuelTypeSet BitFor(FuelType type) => type switch
    {
        FuelType.Petrol => FuelTypeSet.Petrol,
        FuelType.Diesel => FuelTypeSet.Diesel,
        FuelType.CNG => FuelTypeSet.CNG,
        _ => FuelTypeSet.None
    };

    /// <summary>
    /// True when the vehicle's allowed set permits <paramref name="type"/>. A set of <see cref="FuelTypeSet.None"/>
    /// (legacy rows with no stored set) falls back to the vehicle's single primary <paramref name="primary"/>.
    /// </summary>
    public static bool Allows(FuelTypeSet allowed, FuelType type, FuelType primary) =>
        (allowed == FuelTypeSet.None ? BitFor(primary) : allowed).HasFlag(BitFor(type));
}
