using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TreasurySgsCacheTests
{
    private sealed class Source : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Queries = [];
        public Func<CancellationToken, Task<string>> Reply = _ => Task.FromResult("[]");
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Queries.Add(request.RequestUri!.Query);
            return new HttpResponseMessage { Content = new StringContent(await Reply(ct)) };
        }
    }

    [Theory]
    [InlineData(true, "bcb_sgs1_daily_ptax_v3.fresh")]
    [InlineData(false, "bcb_sgs12_daily_cdi_v2.fresh")]
    public async Task RefreshMergesWithoutMutatingPreviousAndKeepsLastGoodOnFailure(bool ptax, string freshness)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Source();
        var service = new TreasuryPriceService(source, cache, null!);
        Task<IReadOnlyDictionary<DateOnly, double>> Read(CancellationToken ct = default) =>
            ptax ? service.GetDailyPtaxSalesAsync(ct) : service.GetHistoricalDailyCdiPctAsync(ct);

        source.Reply = _ => Task.FromResult("""
            [{"data":"02/01/2025","valor":"1"},{"data":"14/02/2025","valor":"2"}]
            """);
        var original = await Read();
        cache.Remove(freshness);
        source.Reply = _ => Task.FromResult("""
            [{"data":"17/02/2025","valor":"4"},{"data":"14/02/2025","valor":"3"}]
            """);
        var merged = await Read();
        Assert.Contains("dataInicial=07/02/2025", source.Queries.Last());
        Assert.Equal(2, original[new DateOnly(2025, 2, 14)]);
        Assert.Equal(3, merged[new DateOnly(2025, 2, 14)]);
        Assert.Equal(1, merged[new DateOnly(2025, 1, 2)]);
        Assert.Equal(4, merged[new DateOnly(2025, 2, 17)]);

        foreach (var response in new[] { "[]", "malformed", null })
        {
            cache.Remove(freshness);
            source.Reply = _ => response is null ? throw new HttpRequestException() : Task.FromResult(response);
            Assert.Same(merged, await Read());
            Assert.Same(merged, await Read());
        }
        Assert.Equal(5, source.Queries.Count);
        cache.Remove(freshness);
        using var caller = new CancellationTokenSource();
        source.Reply = token =>
        {
            caller.Cancel();
            return Task.FromCanceled<string>(token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(caller.Token));
        source.Reply = _ => Task.FromResult("[]");
        Assert.Same(merged, await Read());
        Assert.Equal(7, source.Queries.Count);
    }

    [Fact]
    public async Task ConcurrentMonthlyAndDailyPtaxShareOneRefreshAcrossInstances()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Source();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Reply = _ => pending.Task;
        var daily = new TreasuryPriceService(source, cache, null!).GetDailyPtaxSalesAsync(default);
        var monthly = new TreasuryPriceService(source, cache, null!).GetHistoricalMonthlyPtaxUsdBrlAsync(default);
        pending.SetResult("""
            [{"data":"17/02/2025","valor":"4"},{"data":"14/02/2025","valor":"3"}]
            """);
        Assert.Equal(2, (await daily).Count);
        Assert.Equal(4, (await monthly)["2025-02"]);
        Assert.Single(source.Queries);
    }
}
