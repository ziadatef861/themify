using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace Themify.Desktop.Widgets;

public sealed record GeoPlace(string Name, string Region, string Country, double Lat, double Lon)
{
    public string Label => string.Join(", ", new[] { Name, Region, Country }.Where(s => s.Length > 0));
}

/// <summary>Open-Meteo forecast + geocoding (no API key). Only called once the user has picked a location.</summary>
public static class Weather
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "Themify-Desktop" } } };

    public static async Task<List<GeoPlace>> SearchAsync(string query, CancellationToken ct)
    {
        var url = $"https://geocoding-api.open-meteo.com/v1/search?count=6&language=en&format=json&name={Uri.EscapeDataString(query)}";
        var json = JsonNode.Parse(await Http.GetStringAsync(url, ct));
        return (json?["results"] as JsonArray ?? []).Select(r => new GeoPlace(
            (string?)r!["name"] ?? "", (string?)r["admin1"] ?? "", (string?)r["country"] ?? "",
            (double?)r["latitude"] ?? 0, (double?)r["longitude"] ?? 0)).ToList();
    }

    public static Task<string> ForecastJsonAsync(double lat, double lon, bool fahrenheit, CancellationToken ct) => Http.GetStringAsync(
        string.Create(CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code,wind_speed_10m,is_day&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1{(fahrenheit ? "&temperature_unit=fahrenheit" : "")}"), ct);

    public static (double Temp, string Unit, int Code, double Wind, double? Hi, double? Lo) Parse(string json)
    {
        var j = JsonNode.Parse(json)!;
        var c = j["current"]!;
        return ((double?)c["temperature_2m"] ?? double.NaN, (string?)j["current_units"]?["temperature_2m"] ?? "°C",
            (int?)c["weather_code"] ?? -1, (double?)c["wind_speed_10m"] ?? 0,
            (double?)j["daily"]?["temperature_2m_max"]?[0], (double?)j["daily"]?["temperature_2m_min"]?[0]);
    }

    /// <summary>WMO weather interpretation codes (Open-Meteo docs) → text + Segoe Fluent glyph.</summary>
    public static (string Text, string Glyph) Describe(int code) => code switch
    {
        0 => ("Clear sky", ""),
        1 => ("Mainly clear", ""),
        2 => ("Partly cloudy", ""),
        3 => ("Overcast", ""),
        45 or 48 => ("Fog", ""),
        51 or 53 or 55 or 56 or 57 => ("Drizzle", ""),
        61 or 63 or 65 or 66 or 67 => ("Rain", ""),
        71 or 73 or 75 or 77 => ("Snow", ""),
        80 or 81 or 82 => ("Rain showers", ""),
        85 or 86 => ("Snow showers", ""),
        95 or 96 or 99 => ("Thunderstorm", ""),
        _ => ("Unknown", ""),
    };
}
