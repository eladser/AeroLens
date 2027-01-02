using System.Text.Json;

namespace AeroLens.Api.Services;

// adsb.fi open data - no key, 1 request a second, 250 nm per request
// Docs and terms: https://github.com/adsbfi/opendata
public class AdsbFiClient(HttpClient http, TimeSpan? spacing = null)
{
    private const string ApiBaseUrl = "https://opendata.adsb.fi/api/v3";

    // 250 nm circles over the busiest skies. The map opens on the US, so that part comes first
    public static readonly IReadOnlyList<(double Lat, double Lon)> Areas =
    [
        (29, -82),      // Florida
        (37, -82),      // Appalachia
        (42, -76),      // New York
        (49, 4),        // Paris, Brussels, London
        (36, -115),     // Las Vegas
        (38, -103),     // Colorado
        (42, -90),      // Chicago
        (33, -93),      // Dallas
        (46, 14),       // Alps
        (42, -1),       // Spain
        (47, -119),     // Seattle
        (29, -100),     // South Texas
        (37, -122),     // San Francisco
        (38, -9),       // Lisbon
        (32, -88),      // Gulf coast
        (42, -109),     // Wyoming
        (53, 15),       // Berlin
        (52, -3),       // Ireland and Wales
        (40, -96),      // Kansas City
        (44, 21),       // Balkans
        (42, 9),        // Corsica
        (33, -110),     // Phoenix
        (41, 28.8),     // Istanbul
        (32, 34.9),     // Tel Aviv
        (25.2, 55.3),   // Dubai
        (28.6, 77.2),   // Delhi
        (13.7, 100.7),  // Bangkok
        (35.7, 139.7),  // Tokyo
        (-23.5, -46.6), // Sao Paulo
        (19.4, -99.1)   // Mexico City
    ];

    // Static, because the limit counts every request from this server
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _lastRequest;
    private readonly TimeSpan _spacing = spacing ?? TimeSpan.FromMilliseconds(1050);

    private async Task<HttpResponseMessage> GetAsync((double Lat, double Lon) area, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var wait = _lastRequest + _spacing - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            return await http.GetAsync(FormattableString.Invariant($"{ApiBaseUrl}/lat/{area.Lat}/lon/{area.Lon}/dist/250"), ct);
        }
        finally
        {
            _lastRequest = DateTime.UtcNow; // counted from the answer, a slow request would end up too close to the next
            Gate.Release();
        }
    }

    public async Task<IReadOnlyList<AircraftState>> GetAreaAsync((double Lat, double Lon) area, CancellationToken ct = default)
    {
        using var response = await GetAsync(area, ct);
        response.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.GetProperty("ac").EnumerateArray()
            .Select(ParseAircraft)
            .Where(a => a.Latitude.HasValue && a.Longitude.HasValue)
            .ToList();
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
            using var response = await GetAsync(Areas[0], ct);

            if (!response.IsSuccessStatusCode)
                return (false, $"HTTP {(int)response.StatusCode}");

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            var count = doc.RootElement.TryGetProperty("ac", out var ac)
                ? ac.GetArrayLength() : 0;

            return (true, $"OK - {count} aircraft in one area");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
