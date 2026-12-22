namespace Themify.Desktop.Widgets;

/// <summary>Sunrise/sunset from latitude/longitude (NOAA "sunrise equation"), computed locally, accurate to about a minute.</summary>
public static class SunCalc
{
    /// <summary>UTC sunrise/sunset for the given date. null/null = polar night, (min, max) = midnight sun.</summary>
    public static (DateTime? Rise, DateTime? Set, bool AlwaysUp) Times(DateOnly date, double lat, double lon)
    {
        const double rad = Math.PI / 180;
        var jd = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).ToOADate() + 2415018.5; // Julian date at 00:00 UTC
        var n = Math.Ceiling(jd - 2451545.0 + 0.0008);
        var jStar = n - lon / 360.0;
        var m = (357.5291 + 0.98560028 * jStar) % 360;
        var c = 1.9148 * Math.Sin(m * rad) + 0.02 * Math.Sin(2 * m * rad) + 0.0003 * Math.Sin(3 * m * rad);
        var lambda = (m + c + 180 + 102.9372) % 360;
        var transit = 2451545.0 + jStar + 0.0053 * Math.Sin(m * rad) - 0.0069 * Math.Sin(2 * lambda * rad);
        var decl = Math.Asin(Math.Sin(lambda * rad) * Math.Sin(23.4397 * rad));
        var cosH = (Math.Sin(-0.833 * rad) - Math.Sin(lat * rad) * Math.Sin(decl)) / (Math.Cos(lat * rad) * Math.Cos(decl));
        if (cosH > 1) return (null, null, false);
        if (cosH < -1) return (null, null, true);
        var h = Math.Acos(cosH) / rad / 360;
        static DateTime FromJd(double j) => DateTime.SpecifyKind(DateTime.FromOADate(j - 2415018.5), DateTimeKind.Utc);
        return (FromJd(transit - h), FromJd(transit + h), false);
    }

    /// <summary>"52.37, 4.89" → (lat, lon); null if invalid.</summary>
    public static (double Lat, double Lon)? ParseLatLon(string s)
    {
        var p = s.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (p.Length != 2 || !double.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lon)
            || Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return null;
        return (lat, lon);
    }
}
