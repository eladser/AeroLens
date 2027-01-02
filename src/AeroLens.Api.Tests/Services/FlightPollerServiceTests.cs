using System.Net;
using AeroLens.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AeroLens.Api.Tests.Services;

public class FlightPollerServiceTests
{
    private const string OnePlane = """{"ac":[{"hex":"abc123","lat":51.5,"lon":-0.1}]}""";

    private class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            lock (Urls) Urls.Add(req.RequestUri!.ToString());
            return Task.FromResult(reply(req));
        }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static (FlightPollerService Poller, FlightCache Cache, Mock<IClientProxy> Clients) Create(Handler openSky, Handler adsbLol)
    {
        var clients = new Mock<IClientProxy>();
        var hub = new Mock<IHubContext<AircraftHub>>();
        hub.Setup(h => h.Clients.All).Returns(clients.Object);
        var cache = new FlightCache();
        var poller = new FlightPollerService(
            new OpenSkyClient(new HttpClient(openSky), new ConfigurationBuilder().Build(), NullLogger<OpenSkyClient>.Instance),
            new AdsbLolClient(new HttpClient(adsbLol), NullLogger<AdsbLolClient>.Instance),
            cache, hub.Object, NullLogger<FlightPollerService>.Instance);
        return (poller, cache, clients);
    }

    [Fact]
    public async Task OpenSkyTimeout_UsesFallback()
    {
        // what HttpClient throws when its timeout runs out
        var openSky = new Handler(_ => throw new TaskCanceledException("timeout", new TimeoutException()));
        var (poller, cache, _) = Create(openSky, new Handler(_ => Ok(OnePlane)));

        await poller.PollAsync(CancellationToken.None);

        Assert.Equal("abc123", Assert.Single(cache.Get().States).Icao24);
    }

    [Fact]
    public async Task BrokenOpenSkyResponse_UsesFallback()
    {
        var (poller, cache, _) = Create(new Handler(_ => Ok("<html>")), new Handler(_ => Ok(OnePlane)));

        await poller.PollAsync(CancellationToken.None);

        Assert.Single(cache.Get().States);
    }

    [Fact]
    public async Task FailedBroadcast_DoesNotStopTheService()
    {
        var (poller, cache, clients) = Create(
            new Handler(_ => Ok("""{"states":[["abc123","ELY1",null,null,null,34.9,32.0,1000,false,200,90,0,null,1000]]}""")),
            new Handler(_ => Ok(OnePlane)));
        clients.Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("redis is down"));

        await poller.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && cache.Get().States.Count == 0; i++) await Task.Delay(100);
        await Task.Delay(200);

        Assert.Single(cache.Get().States);
        Assert.False(poller.ExecuteTask!.IsCompleted);
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OpenSky_IsLeftAloneAfterThreeFailures()
    {
        var openSky = new Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var (poller, _, _) = Create(openSky, new Handler(_ => Ok(OnePlane)));

        for (var i = 0; i < 5; i++) await poller.PollAsync(CancellationToken.None);

        Assert.Equal(3, openSky.Urls.Count);
    }

    [Fact]
    public async Task Fallback_StaysInsideTheAdsbLolLimits()
    {
        var adsbLol = new Handler(_ => Ok(OnePlane));
        var client = new AdsbLolClient(new HttpClient(adsbLol), NullLogger<AdsbLolClient>.Instance);

        var states = await client.GetBusyAreasAsync();

        Assert.Single(states); // the same plane from every area
        Assert.InRange(adsbLol.Urls.Count, 1, 9); // about 10 requests a minute are allowed
        Assert.All(adsbLol.Urls, u => Assert.EndsWith("/250", u));
    }
}
