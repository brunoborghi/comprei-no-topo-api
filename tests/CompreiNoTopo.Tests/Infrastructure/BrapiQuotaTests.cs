using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The provider's free plan allows about thirty requests a day: each of these is one way the API used to overspend it.
public class BrapiQuotaTests
{
    private const string Key = "secret-key";
    private const string Index = "{\"results\":[{\"regularMarketPrice\":3600,\"regularMarketChangePercent\":0.5}]}";
    private const string Chart = "{\"chart\":{\"result\":[{\"meta\":{\"regularMarketPrice\":3608.71,\"currency\":\"BRL\"}}]}}";

    private sealed class Net(Func<Uri, HttpResponseMessage> provider, bool feed = false) : HttpMessageHandler, IHttpClientFactory
    {
        public List<HttpRequestMessage> Provider { get; } = [];
        public int Feed { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "brapi.dev")
            {
                lock (Provider) Provider.Add(request);
                return Task.FromResult(provider(request.RequestUri));
            }
            Feed++;
            return Task.FromResult(feed ? Json(Chart) : new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Refused(int seconds)
    {
        var response = Json("{\"error\":true}", HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private static MarketProxyService Market(Net net, MemoryCache cache, string? key = Key) =>
        new(net, cache, brapiToken: () => key, sources: new(() => "yahoo"));

    [Fact]
    public async Task IndexQuoteComesFromTheFeedWithoutSpendingTheProvider()
    {
        var net = new Net(_ => Json(Index), feed: true);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var quote = (await Market(net, cache).GetQuotesAsync(["IFIX"], default))["IFIX"];
        Assert.Equal("yahoo", quote.Source);
        Assert.Equal(3608.71, quote.Price);
        Assert.Empty(net.Provider);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndexFallbackAsksTheProviderOncePerInterval(bool answers)
    {
        var net = new Net(_ => answers ? Json(Index) : new HttpResponseMessage(HttpStatusCode.BadGateway));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = Market(net, cache);
        for (var poll = 0; poll < 3; poll++)
        {
            cache.Remove("quote:IFIX"); // the short quote cache expiring between polls
            var quotes = await market.GetQuotesAsync(["IFIX"], default);
            Assert.Equal(answers, quotes.ContainsKey("IFIX"));
            if (answers) Assert.Equal("brapi", quotes["IFIX"].Source);
        }
        Assert.Single(net.Provider);
    }

    [Fact]
    public async Task QuotaRefusalSilencesTheProviderUntilTheTimeItGave()
    {
        var net = new Net(_ => Refused(3600));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = Market(net, cache);
        // Requests already in flight when the refusal arrives are not recalled, so the first is sent alone.
        Assert.Empty(await market.GetQuotesAsync(["PETR4"], default));
        Assert.Single(net.Provider);
        Assert.True(market.BrapiPaused(true));
        Assert.Empty(await market.GetQuotesAsync(["VALE3", "ITUB4", "IFIX"], default));
        Assert.Single(net.Provider);
        // The public listing has its own limit and is not silenced by the account quota.
        Assert.False(market.BrapiPaused(false));
        await market.GetDynamicAssetProfileAsync("WEGE3", default);
        Assert.Single(net.Provider, r => r.Headers.Authorization != null);
        Assert.Single(net.Provider, r => r.RequestUri!.AbsolutePath.EndsWith("/list", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanRefusalIsLearnedOnceAndNotRepeatedPerTicker()
    {
        var net = new Net(uri => uri.Query.Length > 0
            ? Json("{\"error\":true}", HttpStatusCode.Forbidden)
            : Json("{\"results\":[{\"regularMarketPrice\":10}]}"));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = Market(net, cache);
        Assert.Equal(10, (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Price);
        Assert.Equal(3, net.Provider.Count);
        Assert.Equal(10, (await market.GetQuotesAsync(["VALE3"], default))["VALE3"].Price);
        Assert.Equal(4, net.Provider.Count);
    }

    [Fact]
    public async Task UnknownTickerOrOutageDoesNotWalkThroughEveryShape()
    {
        var net = new Net(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.Empty(await Market(net, cache).GetQuotesAsync(["PETR4"], default));
        Assert.Single(net.Provider);
    }

    [Fact]
    public async Task KeyTravelsOnlyInTheHeaderAndNeverToThePublicListing()
    {
        var net = new Net(uri => uri.AbsolutePath.EndsWith("/list", StringComparison.Ordinal)
            ? Json("{\"stocks\":[],\"availableSectors\":[]}")
            : Json("{\"results\":[{\"regularMarketPrice\":10}]}"));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = Market(net, cache);
        await market.GetQuotesAsync(["PETR4"], default);
        await market.FetchBrapiCatalogAsync("PETR", "stock", null, 5, 1, default);
        Assert.Equal(2, net.Provider.Count);
        Assert.All(net.Provider, r => Assert.DoesNotContain("token", r.RequestUri!.Query, StringComparison.OrdinalIgnoreCase));
        Assert.All(net.Provider, r => Assert.DoesNotContain(Key, r.RequestUri!.AbsoluteUri, StringComparison.Ordinal));
        var quote = Assert.Single(net.Provider, r => !r.RequestUri!.AbsolutePath.EndsWith("/list", StringComparison.Ordinal));
        Assert.Equal(new AuthenticationHeaderValue("Bearer", Key), quote.Headers.Authorization);
        var listing = Assert.Single(net.Provider, r => r.RequestUri!.AbsolutePath.EndsWith("/list", StringComparison.Ordinal));
        Assert.Null(listing.Headers.Authorization);
    }
}
