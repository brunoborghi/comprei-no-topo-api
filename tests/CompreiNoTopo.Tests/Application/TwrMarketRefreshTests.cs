using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class TwrMarketRefreshTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 9, 1, 0, 0, TimeSpan.Zero);
    }

    private sealed class Quotes : ILiveQuoteProvider
    {
        public int Calls;
        public Dictionary<string,IReadOnlyDictionary<DateOnly,double>> Saved { get; } = [];
        public Task<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>> RestoreDailyClosesAsync(
            IReadOnlyList<string> symbols, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>>(
                symbols.Where(Saved.ContainsKey).ToDictionary(x => x, x => Saved[x]));
        public Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (symbol == "VALE3.SA") throw new HttpRequestException();
            static CandleBar Bar(int day, double value) =>
                new(new DateTimeOffset(2026,1,day,13,0,0,TimeSpan.Zero).ToUnixTimeSeconds(),1,1,1,value,1);
            return Task.FromResult<CandleResponsePayload?>(new(symbol, symbol, "", "B3",
                symbol is "BBAS3.SA" or "AAPL" ? "USD" : "BRL", null,null,null,null,null,range,interval,false,
                [Bar(5,77), Bar(6,double.NaN), Bar(7,42), Bar(8,81), Bar(9,82)], ""));
        }
    }

    private static readonly PortfolioTransaction Row = new("1","a","2026-01-01","Negociação","Compra",
        "PETR4","Ações BR",1,10,10,0,"Confirmado","");

    [Fact]
    public async Task ConvertsUsdOnlyWithApplicablePtaxAndAvoidsReusedTicker()
    {
        var market = new ConsolidationMarketContext(
            DailyBrlPrices:new Dictionary<(string,DateOnly),decimal>{ [("AAPL",new(2026,1,5))]=10 },
            DailyPtaxSales:new Dictionary<DateOnly,double>{ [new(2026,1,7)]=5 });
        var apple = Row with { Ticker="AAPL",Currency="USD",AssetClass="Stocks EUA" };
        var provider = new Quotes();
        var result = await TwrMarketRefresh.ExtendAsync(market,[apple,apple with {Ticker="DOC"}],provider,default,new Clock());
        Assert.Equal(1,provider.Calls);
        Assert.Equal(210m,result.DailyBrlPrices![("AAPL",new(2026,1,7))]);
        Assert.Same(market.DailyBrlPrices,(await TwrMarketRefresh.ExtendAsync(market with {DailyPtaxSales=null},
            [apple],provider,default,new Clock())).DailyBrlPrices);
    }

    [Fact]
    public async Task OnlyCompletedBrlBarsAfterReleaseWithoutOverwritingOrMixingSymbols()
    {
        var prices = new Dictionary<(string,DateOnly),decimal> { [("PETR4", new(2026,1,5))] = 10 };
        var provider = new Quotes();
        var result = await TwrMarketRefresh.ExtendAsync(new(DailyBrlPrices: prices),
            [Row, Row, Row with { Ticker = "VALE3" }, Row with { Ticker = "BBAS3" },
                Row with { Ticker = "RDB-X", AssetClass = "Renda Fixa" }], provider, default, new Clock());
        Assert.Single(prices);
        Assert.Equal(3,provider.Calls);
        Assert.Equal(2,result.DailyBrlPrices!.Count);
        Assert.Equal(10m,result.DailyBrlPrices[("PETR4",new DateOnly(2026,1,5))]);
        Assert.Equal(42m,result.DailyBrlPrices[("PETR4",new DateOnly(2026,1,7))]);
    }

    [Fact]
    public async Task NewerUnrelatedObservationDoesNotHideEarlierSymbolCutoff()
    {
        var prices = new Dictionary<(string,DateOnly),decimal>
        {
            [("PETR4",new(2026,1,5))] = 10,
            [("VALE3",new(2026,1,7))] = 123
        };
        var provider = new Quotes();
        var result = await TwrMarketRefresh.ExtendAsync(new(DailyBrlPrices:prices),
            [Row,Row with {Ticker="VALE3"}],provider,default,new Clock());
        Assert.Equal(1,provider.Calls);
        Assert.Equal(42m,result.DailyBrlPrices![("PETR4",new DateOnly(2026,1,7))]);
        Assert.Equal(123m,result.DailyBrlPrices[("VALE3",new DateOnly(2026,1,7))]);
    }

    [Fact]
    public async Task EverySavedObservationSurvivesExternalRequestLimit()
    {
        var provider = new Quotes();
        var rows = Enumerable.Range(0,150).Select(i => Row with { Ticker = $"X{i:D3}3" }).ToArray();
        var prior = new DateOnly(2026,1,6);
        foreach (var row in rows)
            provider.Saved[row.Ticker + ".SA"] = new Dictionary<DateOnly,double>{ [prior] = 87 };
        var result = await TwrMarketRefresh.ExtendAsync(new(DailyBrlPrices:
            new Dictionary<(string,DateOnly),decimal>{ [("PETR4",new(2026,1,5))] = 10 }),
            rows,provider,default,new Clock());
        Assert.Equal(128,provider.Calls);
        Assert.All(rows, row => Assert.Equal(87m,result.DailyBrlPrices![(row.Ticker!,prior)]));
    }

    [Fact]
    public async Task InactiveReleaseNeverFetchesAndCallerCancellationPropagates()
    {
        var provider = new Quotes();
        var context = new ConsolidationMarketContext();
        Assert.Same(context, await TwrMarketRefresh.ExtendAsync(context,[Row],provider,default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TwrMarketRefresh.ExtendAsync(context,[Row],provider,new CancellationToken(true)));
        Assert.Equal(0,provider.Calls);
    }
}
