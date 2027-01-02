using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;

namespace AeroLens.Api.Services;

public class FlightPollerService(
    OpenSkyClient openSky,
    AdsbLolClient adsbLol,
    FlightCache cache,
    IHubContext<AircraftHub> hub,
    ILogger<FlightPollerService> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromMinutes(1); // adsb.lol allows about 10 requests a minute
    private static readonly TimeSpan OpenSkyCooldown = TimeSpan.FromMinutes(5);
    private const int MaxOpenSkyFailures = 3;
    private int _openSkyFailures;
    private DateTime _openSkyRetryAt;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(2000, ct); // let app start

        while (!ct.IsCancellationRequested)
        {
            var delay = FallbackInterval;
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
        var sw = Stopwatch.StartNew();
        var states = await GetOpenSkyAsync(ct);
        var fallback = states.Count == 0;
        if (fallback)
            states = await adsbLol.GetBusyAreasAsync(ct);
        var source = fallback ? "adsb.lol" : "OpenSky";

        if (states.Count > 0)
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

            log.LogInformation("[{Source}] Fetched {Count} aircraft in {Ms}ms",
                source, states.Count, sw.ElapsedMilliseconds);
        }
        else
        {
            log.LogWarning("No aircraft data from any source");
        }

        if (fallback) return FallbackInterval;
        return sw.Elapsed < Interval ? Interval - sw.Elapsed : TimeSpan.Zero;
    }

    private async Task<IReadOnlyList<AircraftState>> GetOpenSkyAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow < _openSkyRetryAt) return [];

        try
        {
            var states = await openSky.GetAllStatesAsync(ct);
            _openSkyFailures = 0;
            return states;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _openSkyFailures++;
            log.LogWarning("OpenSky failed ({Failures}/{Max}), using adsb.lol: {Error}",
                _openSkyFailures, MaxOpenSkyFailures, ex.Message);
            if (_openSkyFailures >= MaxOpenSkyFailures)
            {
                _openSkyFailures = 0;
                _openSkyRetryAt = DateTime.UtcNow + OpenSkyCooldown;
            }
            return [];
        }
    }
}
