using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PersistentDailyClosesTests
{
    private sealed class Offline : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new HttpRequestException("Offline");
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2025,1,9,14,0,0,TimeSpan.Zero);
    }

    // To exercise a process restart, run twice against the same local emulator
    // with a unique demo project, first with phase seed and then with phase read.
    [Fact]
    public async Task DurableHistorySurvivesColdStartWithoutMarket()
    {
        var project = Environment.GetEnvironmentVariable("TEST_DAILY_PROJECT");
        if (project == null) return;
        Assert.StartsWith("demo-daily-",project);
        Assert.Equal("127.0.0.1:18628",Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder { ProjectId=project,
            EmulatorDetection=Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var store = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        var day = new DateOnly(2025,1,7);
        var phase = Environment.GetEnvironmentVariable("TEST_DAILY_PHASE");
        if (phase == "seed")
        {
            Assert.Empty(await store.ReadDailyClosesAsync("PETR4.SA",default));
            await store.AppendDailyClosesAsync("PETR4.SA",new Dictionary<DateOnly,double>{{day,35}},default);
            await store.AppendDailyClosesAsync("PETR4.SA",new Dictionary<DateOnly,double>
                {{day,40},{day.AddDays(1),36},{day.AddDays(-1),-1}},default);
            await store.AppendDailyClosesAsync("AAPL",new Dictionary<DateOnly,double>{{day,200}},default);
        }
        else Assert.Equal("read",phase);
        var saved = await store.ReadDailyClosesAsync("PETR4.SA",default);
        Assert.Equal(2,saved.Count);
        Assert.Equal(35,saved[day]);
        Assert.Equal(36,saved[day.AddDays(1)]);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var provider = new MarketProxyService(new Offline(),memory,store);
        var row = new PortfolioTransaction("1","demo","2025-01-06","Negociação","Compra","PETR4","Ações BR",
            1,10,10,0,"Confirmado","");
        var context = new ConsolidationMarketContext(
            DailyBrlPrices:new Dictionary<(string,DateOnly),decimal>{{("PETR4",day.AddDays(-1)),34}},
            DailyPtaxSales:new Dictionary<DateOnly,double>{{day,5}});
        var result = await TwrMarketRefresh.ExtendAsync(context,
            [row,row with { Id="2",Currency="USD",AssetClass="Stocks EUA",Ticker="AAPL" }],
            provider,default,new Clock());
        Assert.Equal(36m,result.DailyBrlPrices![("PETR4",day.AddDays(1))]);
        Assert.Equal(1000m,result.DailyBrlPrices[("AAPL",day)]);
        Assert.Equal(200,(await store.ReadDailyClosesAsync("AAPL",default))[day]);
    }
}
