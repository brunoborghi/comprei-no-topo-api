using System.Net;
using System.Net.Http.Json;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class DailyCloseHistoryTests
{
    private sealed class Origin(bool available) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public string? Url;
        public HttpClient CreateClient(string name) => new(this,false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Url = request.RequestUri!.Query;
            if (!available) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var times = new[] {22,23,24}.Select(day =>
                new DateTimeOffset(2026,12,day,13,0,0,TimeSpan.Zero).ToUnixTimeSeconds()).ToArray();
            var values = new[] {11.0,12.0,13.0};
            var row = new
            {
                meta = new { symbol = "PETR4.SA", currency = "BRL", marketState = "REGULAR" },
                timestamp = times,
                indicators = new { quote = new[] { new { open = values, high = values, low = values, close = values } } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { chart = new { result = new[] { row } } }) });
        }
    }

    [Fact]
    public async Task PreservesPriorCloseAdds23Not24AndReusesAfterColdStartOrOutage()
    {
        const string symbol = "PETR4.SA";
        var shared = new InMemorySharedMarketRepository();
        var today = new DateOnly(2026,12,24);
        var start = today.AddDays(-3);
        shared.Daily[symbol] = new() { [today.AddDays(-2)] = 10.5 };
        using var online = new Origin(true);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = new MarketProxyService(online,cache,shared);
        var result = await first.GetClosedPricesAsync(symbol,start,today,default);
        Assert.Contains("range=1mo",online.Url);
        Assert.Equal(2,result.Count);
        Assert.Equal(10.5,result[today.AddDays(-2)]);
        Assert.Equal(12,result[today.AddDays(-1)]);
        Assert.False(shared.Daily[symbol].ContainsKey(today));
        using var offline = new Origin(false);
        using var cold = new MemoryCache(new MemoryCacheOptions());
        var restarted = new MarketProxyService(offline,cold,shared);
        var restored = await restarted.GetClosedPricesAsync(symbol,start,today,default);
        Assert.Equal(0,offline.Calls);
        Assert.Equal(12,restored[today.AddDays(-1)]);
        var failed = await restarted.GetClosedPricesAsync(symbol,start,today.AddDays(1),default);
        Assert.True(offline.Calls > 0);
        Assert.Equal(12,failed[today.AddDays(-1)]);
        Assert.False(failed.ContainsKey(today));
    }
}
