using System.Text.Json;

namespace AeroLens.Api.Services;

// adsb.lol API - no auth, about 10 requests a minute, 250 nm per request
// Docs: https://api.adsb.lol/docs
public class AdsbLolClient(HttpClient http, ILogger<AdsbLolClient> log)
{
    private const string ApiBaseUrl = "https://api.adsb.lol/v2";

    // The busiest 250 nm circles. Keep it under 10, see the limit above
    private static readonly (double Lat, double Lon)[] BusyAreas =
    [
        (51.5, -0.1),   // London
        (50.0, 8.6),    // Frankfurt
        (40.4, -3.7),   // Madrid
        (41.9, 12.5),   // Rome
        (40.7, -74.0),  // New York
        (33.7, -84.4),  // Atlanta
        (41.9, -87.9),  // Chicago
        (34.0, -118.3)  // Los Angeles
    ];

    public async Task<IReadOnlyList<AircraftState>> GetAircraftInRadiusAsync(
        double lat, double lon, int radiusNm = 250, CancellationToken ct = default)
    {
        try
        {
            var url = $"{ApiBaseUrl}/point/{lat:F4}/{lon:F4}/{radiusNm}";
            var response = await http.GetAsync(url, ct);

            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("adsb.lol returned HTTP {StatusCode}", (int)response.StatusCode);
                return [];
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            if (!doc.RootElement.TryGetProperty("ac", out var aircraft) ||
                aircraft.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<AircraftState>();
            foreach (var ac in aircraft.EnumerateArray())
            {
                var state = ParseAircraft(ac);
                if (state.Latitude.HasValue && state.Longitude.HasValue)
                    result.Add(state);
            }

            return result;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "adsb.lol request failed");
            return [];
        }
    }

    public async Task<IReadOnlyList<AircraftState>> GetBusyAreasAsync(CancellationToken ct = default)
    {
        var areas = await Task.WhenAll(BusyAreas.Select(a => GetAircraftInRadiusAsync(a.Lat, a.Lon, ct: ct)));
        return areas.SelectMany(a => a).DistinctBy(a => a.Icao24).ToList(); // the circles overlap
    }

    private static AircraftState ParseAircraft(JsonElement ac)
    {
        return new AircraftState(
            Icao24: GetString(ac, "hex") ?? "",
            CallSign: GetString(ac, "flight")?.Trim(),
            Longitude: GetDouble(ac, "lon"),
            Latitude: GetDouble(ac, "lat"),
            Altitude: GetAltitude(ac),
            Velocity: GetDouble(ac, "gs") is double gs ? gs * 0.514444 : null,
            Heading: GetDouble(ac, "track"),
            OnGround: GetString(ac, "alt_baro") == "ground",
            AircraftType: GetString(ac, "t")
        );
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;

    private static double? GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetDouble() : null;

    private static double? GetAltitude(JsonElement ac)
    {
        if (ac.TryGetProperty("alt_baro", out var alt))
        {
            if (alt.ValueKind == JsonValueKind.Number)
                return alt.GetDouble() * 0.3048;
            if (alt.ValueKind == JsonValueKind.String && alt.GetString() == "ground")
                return 0;
        }
        if (ac.TryGetProperty("alt_geom", out var altGeom) && altGeom.ValueKind == JsonValueKind.Number)
            return altGeom.GetDouble() * 0.3048;

        return null;
    }

    public async Task<(bool ok, string message)> TestAsync(CancellationToken ct = default)
    {
        try
        {
            var url = $"{ApiBaseUrl}/point/51.5/-0.1/50";
            var response = await http.GetAsync(url, ct);

            if (!response.IsSuccessStatusCode)
                return (false, $"HTTP {(int)response.StatusCode}");

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            var count = doc.RootElement.TryGetProperty("ac", out var ac)
                ? ac.GetArrayLength() : 0;

            return (true, $"OK - {count} aircraft");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
