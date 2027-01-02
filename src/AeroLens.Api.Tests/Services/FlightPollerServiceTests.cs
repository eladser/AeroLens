using System.Net;
using AeroLens.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AeroLens.Api.Tests.Services;

public class FlightPollerServiceTests
{
    private const string FromAdsbFi = """{"ac":[{"hex":"adsbfi","lat":51.5,"lon":-0.1}]}""";
    private const string FromOpenSky = """{"states":[["opensk","ELY1",null,null,null,34.9,32.0,1000,false,200,90,0,null,1000]]}""";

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

    private static HttpResponseMessage Down() => throw new TaskCanceledException("timeout", new TimeoutException()); // what HttpClient throws when its timeout runs out

    private readonly Viewers _viewers = new();
    private readonly FlightCache _cache = new();
    private readonly Mock<IClientProxy> _clients = new();

    private FlightPollerService Create(Handler adsbFi, Handler openSky)
    {
        var hub = new Mock<IHubContext<AircraftHub>>();
        hub.Setup(h => h.Clients.All).Returns(_clients.Object);
        return new FlightPollerService(
            new AdsbFiClient(new HttpClient(adsbFi), TimeSpan.Zero),
            new OpenSkyClient(new HttpClient(openSky), new ConfigurationBuilder().Build(), NullLogger<OpenSkyClient>.Instance),
            _cache, _viewers, hub.Object, NullLogger<FlightPollerService>.Instance);
    }

    [Fact]
    public async Task AdsbFi_IsUsedFirst_AndOverlapsAreMerged()
    {
        var adsbFi = new Handler(_ => Ok(FromAdsbFi));
        var openSky = new Handler(_ => Ok(FromOpenSky));

        await Create(adsbFi, openSky).PollAsync(CancellationToken.None);

        Assert.Equal("adsbfi", Assert.Single(_cache.Get().States).Icao24);
        Assert.Equal(AdsbFiClient.Areas.Count, adsbFi.Urls.Count);
        Assert.Contains("https://opendata.adsb.fi/api/v3/lat/32/lon/34.9/dist/250", adsbFi.Urls);
        Assert.Empty(openSky.Urls);
    }

    [Fact]
    public async Task FirstVisitor_GetsAPartialMapBeforeTheRoundEnds()
    {
        var adsbFi = new Handler(_ => Ok(FromAdsbFi));
        var poller = Create(adsbFi, new Handler(_ => Down()));
        var sentAfter = new List<int>();
        _clients.Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback(() => sentAfter.Add(adsbFi.Urls.Count)).Returns(Task.CompletedTask);

        await poller.PollAsync(CancellationToken.None);
        await poller.PollAsync(CancellationToken.None);

        Assert.Equal([5, 15, 30, 60], sentAfter);
    }

    [Fact]
    public async Task AFewFailedAreas_DoNotStopTheRound()
    {
        var n = 0;
        var openSky = new Handler(_ => Ok(FromOpenSky));

        await Create(new Handler(_ => ++n <= 2 ? Down() : Ok(FromAdsbFi)), openSky).PollAsync(CancellationToken.None);

        Assert.Equal("adsbfi", Assert.Single(_cache.Get().States).Icao24);
        Assert.Empty(openSky.Urls);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("429")]
    [InlineData("html")]
    [InlineData("empty")]
    public async Task AdsbFiDown_FallsBackToOpenSky_AndIsLeftAlone(string how)
    {
        var adsbFi = new Handler(_ => how switch
        {
            "timeout" => Down(),
            "429" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            "html" => Ok("<html>"),
            _ => Ok("""{"ac":[]}""")
        });
        var poller = Create(adsbFi, new Handler(_ => Ok(FromOpenSky)));

        var delay = await poller.PollAsync(CancellationToken.None);
        var calls = adsbFi.Urls.Count;
        await poller.PollAsync(CancellationToken.None);

        Assert.Equal("opensk", Assert.Single(_cache.Get().States).Icao24);
        Assert.Equal(calls, adsbFi.Urls.Count);
        Assert.True(delay >= TimeSpan.FromSeconds(87)); // 4,000 credits a day, 4 per request
    }

    [Fact]
    public async Task BothDown_TriesAdsbFiAgainNextTime()
    {
        var adsbFi = new Handler(_ => Down());
        var poller = Create(adsbFi, new Handler(_ => Down()));

        await poller.PollAsync(CancellationToken.None);
        await poller.PollAsync(CancellationToken.None);

        Assert.Equal(6, adsbFi.Urls.Count);
    }

    [Fact]
    public async Task NothingIsFetchedUntilSomeoneIsWatching()
    {
        var adsbFi = new Handler(_ => Ok(FromAdsbFi));
        var poller = Create(adsbFi, new Handler(_ => Down()));
        await poller.StartAsync(CancellationToken.None);
        await Task.Delay(700);
        Assert.Empty(adsbFi.Urls);

        _viewers.Connected();
        await WaitForPlanes();
        _viewers.Disconnected();
        await poller.StopAsync(CancellationToken.None);

        Assert.Single(_cache.Get().States);
        Assert.False(_viewers.Any);
    }

    [Fact]
    public async Task FailedBroadcast_DoesNotStopTheService()
    {
        _clients.Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("redis is down"));
        var poller = Create(new Handler(_ => Ok(FromAdsbFi)), new Handler(_ => Down()));
        _viewers.Connected();

        await poller.StartAsync(CancellationToken.None);
        await WaitForPlanes();
        await Task.Delay(200);

        Assert.Single(_cache.Get().States);
        Assert.False(poller.ExecuteTask!.IsCompleted);
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AdsbFiClient_KeepsItsDistanceBetweenRequests()
    {
        var spacing = TimeSpan.FromMilliseconds(100);
        var client = new AdsbFiClient(new HttpClient(new Handler(_ => Ok(FromAdsbFi))), spacing);
        var start = DateTime.UtcNow;

        await Task.WhenAll(AdsbFiClient.Areas.Take(5).Select(a => client.GetAreaAsync(a)));

        Assert.True(DateTime.UtcNow - start >= 4 * spacing - TimeSpan.FromMilliseconds(20));
    }

    private async Task WaitForPlanes()
    {
        for (var i = 0; i < 50 && _cache.Get().States.Count == 0; i++) await Task.Delay(100);
    }
}
