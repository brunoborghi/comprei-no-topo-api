using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class QuoteSparklineTests
{
    private sealed class Origin(object response) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }

    private static object Chart(long?[] timestamp, object?[] close) => new
    {
        chart = new
        {
            result = new[]
            {
                new
                {
                    meta = new { regularMarketPrice = 25.5, currency = "BRL" },
                    timestamp,
                    indicators = new { quote = new[] { new { close } } }
                }
            }
        }
    };

    [Fact]
    public async Task QuotesReuseTheSameRequestAndCacheOnlyDatedValidClosesInTimeOrder()
    {
        var upstream = new Origin(Chart(
            [3, 2, 1, 4, 5, 6, 7, null, 8, 9, 9, 10, 11],
            [3.5, 2.5, 1.5, 4.5, 5.5, 0, null, 102, -1, 9.4, 9.5, "x", 11.5, 100]));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(upstream, cache);
        var quotes = await market.GetQuotesAsync(["PETR4", "petr4"], default);
        var cached = await market.GetQuotesAsync(["PETR4"], default);
        Assert.Equal(1, upstream.Calls);
        Assert.Equal(25.5, quotes["PETR4"].Price);
        Assert.Equal(new double[] { 3.5, 4.5, 5.5, 9.5, 11.5 }, cached["PETR4"].Sparkline);
        var json = JsonSerializer.SerializeToElement(quotes["PETR4"], JsonSerializerOptions.Web);
        Assert.Equal(5, json.GetProperty("sparkline").GetArrayLength());
    }

    [Fact]
    public async Task SingleObservationKeepsQuoteAndOmitsSeries()
    {
        var upstream = new Origin(Chart([1, 2, 3], [null, 20, 0]));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(upstream, cache);
        var quote = (await market.GetQuotesAsync(["PETR4"], default))["PETR4"];
        Assert.Equal(25.5, quote.Price);
        Assert.Null(quote.Sparkline);
        Assert.False(JsonSerializer.SerializeToElement(quote, JsonSerializerOptions.Web).TryGetProperty("sparkline", out _));
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task BrapiUsesOnlyHistoryAlreadyPresentInIndexResponse()
    {
        var upstream = new Origin(new
        {
            results = new[] { new { regularMarketPrice = 3000, historicalDataPrice = new[]
            {
                new { date = 2, close = 2950 }, new { date = 1, close = 2900 }
            } } }
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(upstream, cache, sources: new(() => "yahoo"));
        var quote = (await market.GetQuotesAsync(["IFIX"], default))["IFIX"];
        Assert.Equal(new double[] { 2900, 2950 }, quote.Sparkline);
        // The feed is asked first (two symbols, neither answers with a chart), then the provider once.
        Assert.Equal(3, upstream.Calls);
    }
}
