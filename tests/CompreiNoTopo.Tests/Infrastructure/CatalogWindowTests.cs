using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class CatalogWindowTests
{
    sealed class Origin(Func<int, int, object> next) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var page = query.TryGetValue("page", out var value) ? int.Parse(value.ToString()) : 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(next(page, ++Calls)) });
        }
    }
    static object Fund(int i, string sub = "fii") => new { stock = $"X{i:000}11", name = "Teste", type = "fund", subType = sub, volume = 10 };
    static async Task<JsonElement> Read(MarketProxyService service, int page, string? cursor = null, string? search = null, int size = 60)
        => JsonSerializer.SerializeToElement(await service.GetCatalogAsync("fiis", search, null, size, page, default, cursor), JsonSerializerOptions.Web);
    [Fact]
    public async Task ContradictoryContinuationKeepsDataAndAllowsRetry()
    {
        var origin = new Origin((_, n) => new { totalCount = 1, hasNextPage = n == 1, stocks = new[] { Fund(1) } });
        var service = new MarketProxyService(origin, new MemoryCache(new MemoryCacheOptions()), sources: new(() => "yahoo"));
        var result = await Read(service, 1);
        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("hasMore").GetBoolean());
        Assert.False(result.GetProperty("totalKnown").GetBoolean());
        Assert.Equal(1, result.GetProperty("items").GetArrayLength());
        Assert.Equal("end", (await Read(service, 1)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RollbackKeepsLastAndStableOrder()
    {
        string? mode = null;
        var origin = new Origin((p, n) => new { totalCount = 2, stocks = n == 1 ? new[] { Fund(2), Fund(1) } : new[] { Fund(4), Fund(5) } });
        var service = new MarketProxyService(origin, new MemoryCache(new MemoryCacheOptions()), catalogMode: () => mode, sources: new(() => "yahoo"));
        var first = await Read(service, 1);
        Assert.Equal("X00111", first.GetProperty("items")[0].GetProperty("symbol").GetString());
        mode = "legacy";
        var legacy = await Read(service, 1);
        Assert.Equal("partial", legacy.GetProperty("status").GetString());
        Assert.Equal(2, legacy.GetProperty("items").GetArrayLength());
        mode = "last";
        Assert.Equal(first.GetRawText(), (await Read(service, 1)).GetRawText());
        Assert.Equal(2, origin.Calls);
    }

    [Fact]
    public async Task CacheIsolationAndLimits()
    {
        var origin = new Origin((p, n) => new { totalCount = 2, stocks = new[] { Fund(p) } });
        MarketProxyService Fresh() => new(origin, new MemoryCache(new MemoryCacheOptions()), sources: new(() => "yahoo"));
        var service = Fresh();
        var pages = await Task.WhenAll(Enumerable.Range(1, 8).Select(_ => Read(service, 1, size: 1)));
        Assert.Equal(1, origin.Calls);
        var cursor = pages[0].GetProperty("nextCursor").GetString();
        Assert.Equal("expired", (await Read(Fresh(), 2, cursor, size: 1)).GetProperty("status").GetString());
        Assert.Equal("partial", (await Read(service, 251, size: 1)).GetProperty("status").GetString());
        Assert.Equal(1, origin.Calls);
    }
    [Fact]
    public async Task TwelvePagesWithEtfsMissingPriceDuplicateAndUnknown()
    {
        var origin = new Origin((p, _) => new
        {
            currentPage = p,
            totalCount = 703,
            stocks = Enumerable.Range(1 + 60 * (p - 1), p == 12 ? 43 : 60)
            .Select(i => i == 121 ? Fund(1) : Fund(i, p == 2 ? "etf" : i == 122 ? "other" : "fii")).ToArray()
        });
        var service = new MarketProxyService(origin, new MemoryCache(new MemoryCacheOptions()), sources: new(() => "yahoo"));
        string? cursor = null;
        HashSet<string> ids = [];
        for (int p = 1; p <= 12; p++)
        {
            var result = await Read(service, p, cursor);
            var rows = result.GetProperty("items");
            foreach (var row in rows.EnumerateArray())
            {
                Assert.True(ids.Add(row.GetProperty("symbol").GetString()!));
                Assert.Equal(JsonValueKind.Null, row.GetProperty("price").ValueKind);
            }
            if (p == 2) Assert.Equal(0, rows.GetArrayLength());
            cursor = result.GetProperty("nextCursor").GetString();
            Assert.Equal(p < 12, cursor != null);
            if (p < 12) Assert.Equal(JsonValueKind.Null, result.GetProperty("eligibleTotal").ValueKind);
            else
            {
                Assert.Equal(641, result.GetProperty("eligibleTotal").GetInt32());
                Assert.Equal(1, result.GetProperty("unknownCount").GetInt32());
            }
        }
        Assert.Equal(641, ids.Count);
        Assert.Contains("X70311", ids);
        await Read(service, 1);
        Assert.Equal(12, origin.Calls);
    }
    [Fact]
    public async Task Page26AndEmptySource()
    {
        var origin = new Origin((p, _) => new { currentPage = p, hasNextPage = p < 26, stocks = p == 2 ? Array.Empty<object>() : new[] { Fund(p, p == 26 ? "fii" : "etf") } });
        var service = new MarketProxyService(origin, new MemoryCache(new MemoryCacheOptions()), sources: new(() => "yahoo"));
        string? cursor = null;
        for (int p = 1; p <= 26; p++)
        {
            var result = await Read(service, p, cursor, size: 1);
            cursor = result.GetProperty("nextCursor").GetString();
            Assert.Equal(p == 26 ? "end" : "continue", result.GetProperty("status").GetString());
            if (p == 26) Assert.Equal(1, result.GetProperty("eligibleTotal").GetInt32());
        }
    }
    [Theory]
    [InlineData("repeat")]
    [InlineData("wrongPage")]
    [InlineData("offline")]
    public async Task InterruptAndRetry(string failure)
    {
        var origin = new Origin((p, n) =>
        {
            if (n == 2 && failure == "offline") throw new HttpRequestException();
            return new { currentPage = n == 2 && failure == "wrongPage" ? 1 : p, totalCount = 2, stocks = new[] { Fund(n == 2 && failure == "repeat" ? 1 : p) } };
        });
        var service = new MarketProxyService(origin, new MemoryCache(new MemoryCacheOptions()), sources: new(() => "yahoo"));
        var first = await Read(service, 1, size: 1);
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.Equal("expired", (await Read(service, 2, cursor, "changed", 1)).GetProperty("status").GetString());
        Assert.Equal("interrupted", (await Read(service, 2, cursor, size: 1)).GetProperty("status").GetString());
        Assert.Equal("end", (await Read(service, 2, cursor, size: 1)).GetProperty("status").GetString());
        Assert.Equal(3, origin.Calls);
    }
}
