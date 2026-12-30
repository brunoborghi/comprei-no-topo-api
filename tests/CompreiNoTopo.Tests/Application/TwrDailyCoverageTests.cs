using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class TwrDailyCoverageTests
{
    // Monday the 12th in Brazil. The 10th and the 11th are a weekend.
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 12, 15, 0, 0, TimeSpan.Zero);
    }

    private sealed class Coins(bool hang = false) : OfflineQuoteProvider
    {
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Asked = [];

        public override async Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct)
        {
            Asked.Add(symbol);
            if (hang) await Task.Delay(Timeout.Infinite, ct);
            static CandleBar Bar(int day) =>
                new(new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), 1, 1, 1, 100 + day, 1);
            return new(symbol, symbol, "", "CCC", "USD", null, null, null, null, null, range, interval, false,
                [.. Enumerable.Range(4, 9).Select(Bar)], "");
        }
    }

    private static DateOnly Day(int day) => new(2026, 1, day);

    private static PortfolioTransaction Buy(string ticker, string assetClass, string currency = "BRL") =>
        new(ticker, "a", "2026-01-06", "Negocia\u00e7\u00e3o", "Compra", ticker, assetClass, 2, 500, 1000, 0, "Confirmado", "", Currency: currency);

    private static ConsolidationMarketContext Market => new(
        DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("PETR4", Day(5))] = 10 },
        DailyPtaxSales: new Dictionary<DateOnly, double> { [Day(6)] = 5, [Day(7)] = 5.1, [Day(9)] = 5.2 },
        DailyTreasuryPu: new Dictionary<string, IReadOnlyDictionary<DateOnly, double>>
        {
            ["TESOURO-IPCA45"] = new Dictionary<DateOnly, double>
            {
                [Day(5)] = 1,
                [Day(6)] = 510,
                [Day(7)] = 520,
                [Day(8)] = 530.25,
                [Day(9)] = 540,
                [Day(12)] = 999
            }
        });

    private static Dictionary<string, int> Estimates(ConsolidationMarketContext market, PortfolioTransaction row, int end) =>
        DailyTwr.Build([row], Day(end), market, new(0, 0, 0, 0, 0, [], [], []))!.Months.Single().Estimates;

    [Theory]
    [InlineData("Tesouro")]
    [InlineData("Tesouro Direto")]
    public async Task AHeldBondIsPricedOnEveryBusinessDayAfterTheReleaseAndBeforeToday(string assetClass)
    {
        var row = Buy("TESOURO-IPCA45", assetClass);
        var provider = new Coins();
        var result = await TwrMarketRefresh.ExtendAsync(Market, [row], provider, default, new Clock());

        Assert.Empty(provider.Asked);
        Assert.Equal([Day(6), Day(7), Day(8), Day(9)],
            result.DailyBrlPrices!.Keys.Where(k => k.Symbol == "TESOURO-IPCA45").Select(k => k.Day).Order());
        Assert.Equal(530.25m, result.DailyBrlPrices[("TESOURO-IPCA45", Day(8))]);
        var estimates = Estimates(result, row, 9);
        Assert.DoesNotContain("ledger_cost", estimates.Keys);
        Assert.DoesNotContain("carried_price", estimates.Keys);
        // The weekend has no session, so there is no price to miss. A business day without one carries the last.
        Assert.DoesNotContain("carried_price", Estimates(result, row, 11).Keys);
        var gap = result with { DailyBrlPrices = result.DailyBrlPrices.Where(p => p.Key != ("TESOURO-IPCA45", Day(8))).ToDictionary() };
        Assert.Equal(1, Estimates(gap, row, 9)["carried_price"]);
        // The current day is still open and does not count.
        Assert.Equal(3, Estimates(Market, row, 9)["ledger_cost"]);
    }

    [Theory]
    [InlineData("TESOURO-IPCA", "Tesouro")] // names no bond, or more than one
    [InlineData("TESOURO-IPCA45", "Renda Fixa")]
    public async Task ABondWithoutAnExactMatchKeepsTheLedgerValue(string ticker, string assetClass)
    {
        var market = Market;
        Assert.Same(market, await TwrMarketRefresh.ExtendAsync(market, [Buy(ticker, assetClass)], new Coins(), default, new Clock()));
        Assert.Equal(3, Estimates(market, Buy(ticker, assetClass), 9)["ledger_cost"]);
    }

    [Theory]
    [InlineData("BTC", "BRL")]
    [InlineData("BTC", "USD")]
    [InlineData("BTC-USD", "BRL")]
    public async Task AHeldCoinIsPricedInReaisAtThePtaxOfTheDay(string ticker, string currency)
    {
        var provider = new Coins();
        var row = Buy(ticker, "Cripto", currency);
        var prices = (await TwrMarketRefresh.ExtendAsync(Market, [row], provider, default, new Clock())).DailyBrlPrices!;

        Assert.Equal(["BTC-USD"], provider.Asked);
        Assert.Equal(new Dictionary<DateOnly, decimal>
        {
            [Day(6)] = 106 * 5m,
            [Day(7)] = 107 * 5.1m,
            // The 8th is a business day without a rate: no price. The weekend uses the last published one.
            [Day(9)] = 109 * 5.2m,
            [Day(10)] = 110 * 5.2m,
            [Day(11)] = 111 * 5.2m
        }, prices.Where(p => p.Key.Symbol == ticker).ToDictionary(p => p.Key.Day, p => p.Value));
        if (currency == "USD") return;
        var estimates = Estimates(Market with { DailyBrlPrices = prices }, row, 11);
        Assert.DoesNotContain("ledger_cost", estimates.Keys);
        Assert.Equal(1, estimates["carried_price"]);
    }

    [Theory]
    [InlineData("QWERTY")] // unknown: the same letters can be a share or another coin
    [InlineData("BTC-BRL")]
    public async Task ACoinOutsideTheListIsNotGuessed(string ticker)
    {
        var provider = new Coins();
        var market = Market;
        Assert.Same(market, await TwrMarketRefresh.ExtendAsync(market, [Buy(ticker, "Cripto")], provider, default, new Clock()));
        Assert.Empty(provider.Asked);
    }

    [Fact]
    public async Task ASlowSourceStaysInsideTheBudgetAndDoesNotCostTheBondItsPrices()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await TwrMarketRefresh.ExtendAsync(Market, [Buy("BTC", "Cripto"), Buy("TESOURO-IPCA45", "Tesouro")],
            new Coins(hang: true), default, new Clock());
        Assert.InRange(watch.Elapsed.TotalSeconds, 3, 7);
        Assert.DoesNotContain(result.DailyBrlPrices!.Keys, k => k.Symbol == "BTC");
        Assert.Contains(("TESOURO-IPCA45", Day(9)), result.DailyBrlPrices.Keys);
    }
}
