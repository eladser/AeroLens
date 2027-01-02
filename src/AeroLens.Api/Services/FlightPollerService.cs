using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace AeroLens.Api.Services;

public class FlightPollerService(
    AdsbFiClient adsbFi,
    OpenSkyClient openSky,
    FlightCache cache,
    Viewers viewers,
    IHubContext<AircraftHub> hub,
    ILogger<FlightPollerService> log) : BackgroundService
{
    // A world request costs 4 of OpenSky's 4,000 daily credits, so this lasts the whole day
    private static readonly TimeSpan OpenSkyInterval = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AdsbFiCooldown = TimeSpan.FromMinutes(5);
    private const int MaxFailedAreas = 3;
    private DateTime _adsbFiRetryAt;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!viewers.Any)
            {
                await Task.Delay(500, ct);
                continue;
            }

            var delay = RetryInterval;
            try
            {
                delay = await PollAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // an exception that leaves this method stops the whole app
                log.LogError(ex, "Aircraft poll failed");
            }
            await Task.Delay(delay, ct);
        }
    }

    // Returns how long to wait before the next poll
    public async Task<TimeSpan> PollAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow >= _adsbFiRetryAt)
        {
            // going through the areas takes about 35 seconds, so the next round can start right away
            if (await PollAdsbFiAsync(ct)) return TimeSpan.Zero;
            _adsbFiRetryAt = DateTime.UtcNow + AdsbFiCooldown;
        }

        try
        {
            var states = await openSky.GetAllStatesAsync(ct);
            if (states.Count > 0)
            {
                await PublishAsync(states, "OpenSky", ct);
                return OpenSkyInterval;
            }
            log.LogWarning("OpenSky returned no aircraft");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            log.LogWarning("OpenSky failed: {Error}", ex.Message);
        }

        _adsbFiRetryAt = default; // both are down, try them both next time
        return RetryInterval;
    }

    private async Task<bool> PollAdsbFiAsync(CancellationToken ct)
    {
        var planes = new Dictionary<string, AircraftState>(); // the areas overlap
        var showEarly = !cache.IsFresh;
        var failed = 0;

        for (var i = 0; i < AdsbFiClient.Areas.Count; i++)
        {
            try
            {
                foreach (var plane in await adsbFi.GetAreaAsync(AdsbFiClient.Areas[i], ct))
                    planes[plane.Icao24] = plane;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("adsb.fi area {Area} failed: {Error}", i, ex.Message);
                if (++failed == MaxFailedAreas) return false;
            }

            // don't leave the first visitor with an empty map for the whole round
            if (showEarly && i is (4 or 14) && planes.Count > 0)
                await PublishAsync([.. planes.Values], "adsb.fi", ct);
        }

        if (planes.Count == 0) return false;
        await PublishAsync([.. planes.Values], "adsb.fi", ct);
        return true;
    }

    private async Task PublishAsync(IReadOnlyList<AircraftState> states, string source, CancellationToken ct)
    {
        cache.Update(states);

        var payload = new
        {
            timestamp = DateTime.UtcNow,
            count = states.Count,
            source,
            aircraft = states.Select(a => new
            {
                icao24 = a.Icao24,
                callsign = a.CallSign,
                lat = a.Latitude,
                lon = a.Longitude,
                altitude = a.Altitude,
                velocity = a.Velocity,
                heading = a.Heading,
                onGround = a.OnGround
            })
        };
        await hub.Clients.All.SendAsync("AircraftUpdate", payload, ct);

        log.LogInformation("[{Source}] {Count} aircraft", source, states.Count);
    }
}
