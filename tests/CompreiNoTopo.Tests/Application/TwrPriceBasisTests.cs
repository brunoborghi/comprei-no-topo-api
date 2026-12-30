using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

/// An instrument the price release never had, bought long before its last day.
public sealed class TwrPriceBasisTests
{
    private const string Bond = "TESOURO-IPCA45";
    private static readonly DateOnly Bought = new(2025, 11, 3), Cutoff = new(2026, 1, 5), End = new(2026, 1, 9);

    // Monday the 12th in Brazil.
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 12, 15, 0, 0, TimeSpan.Zero);
    }

    private sealed class Coins(DateOnly from) : OfflineQuoteProvider
    {
        public override Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) =>
            Task.FromResult<CandleResponsePayload?>(new(symbol, symbol, "", "CCC", "USD", null, null, null, null, null, range, interval, false,
                [.. Days(from).Select(d => new CandleBar(new DateTimeOffset(d.ToDateTime(default), TimeSpan.Zero).ToUnixTimeSeconds(),
                    1, 1, 1, (double)Unit(d) / 5, 1))], ""));
    }

    private static IEnumerable<DateOnly> Days(DateOnly from) =>
        Enumerable.Range(0, End.DayNumber - from.DayNumber + 1).Select(from.AddDays);

    /// 1,000 on the day of the purchase, plus 5 a day: 1,315 on the last day of the release.
    private static decimal Unit(DateOnly day) => 1000 + 5 * (day.DayNumber - Bought.DayNumber);

    private static PortfolioTransaction Buy(string ticker, string assetClass) =>
        new(ticker, "a", "2025-11-03", "Negocia\u00e7\u00e3o", "Compra", ticker, assetClass, 2, 1000, 2000, 0, "Confirmado", "");

    private static ConsolidationMarketContext Market(DateOnly from) => new(
        DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("PETR4", Cutoff)] = 10 },
        DailyPtaxSales: Days(Bought).ToDictionary(d => d, _ => 5d),
        DailyTreasuryPu: new Dictionary<string, IReadOnlyDictionary<DateOnly, double>>
        {
            [Bond] = Days(from).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, d => (double)Unit(d))
        });

    private static async Task<DailyTwr> Build(DateOnly from, params PortfolioTransaction[] rows)
    {
        var market = await TwrMarketRefresh.ExtendAsync(Market(from), rows, new Coins(from), default, new Clock());
        return DailyTwr.Build(rows, End, market, new(0, 0, 0, 0, 0, [], [], []))!;
    }

    [Theory]
    [InlineData(Bond, "Tesouro")]
    [InlineData("BTC", "Cripto")]
    public async Task EachMonthHasItsOwnReturnWhenThePricesReachThePurchase(string ticker, string assetClass)
    {
        var months = (await Build(Bought, Buy(ticker, assetClass))).Months;

        var closes = new[] { new DateOnly(2025, 11, 30), new DateOnly(2025, 12, 31), End }
            .Select(d => { while (ticker == Bond && !FixedIncomeYieldEngine.IsBusinessDay(d)) d = d.AddDays(-1); return Unit(d); }).ToArray();
        Assert.Equal([closes[0] / 1000, closes[1] / closes[0], closes[2] / closes[1]],
            months.Select(m => decimal.Round(1 + m.ReturnPct!.Value / 100, 12)).ToArray(), (a, b) => Math.Abs(a - b) < 1e-10m);
        Assert.Equal(closes[2] / 1000, 1 + months[^1].LinkedPct!.Value / 100, 10);
        Assert.Equal(2 * closes[2], months[^1].ClosingBalanceBrl);
        Assert.All(months, m => Assert.DoesNotContain("ledger_cost", m.Estimates.Keys));
    }

    [Theory]
    // The days at cost are sessions of the asset: business days for the bond, every day for the coin.
    [InlineData(Bond, "Tesouro", 19, 10)]
    [InlineData("BTC", "Cripto", 28, 14)]
    public async Task TheGainFromBeforeTheFirstPriceIsInTheBalanceAndNotInTheReturnOfThatDay(string ticker, string assetClass,
        int november, int december)
    {
        var first = new DateOnly(2025, 12, 15);
        var months = (await Build(first, Buy(ticker, assetClass))).Months;

        // November is still at the ledger cost, and says so.
        Assert.Equal((0m, 2000m), (months[0].ReturnPct, months[0].ClosingBalanceBrl));
        Assert.Equal(november, months[0].Estimates["ledger_cost"]);
        Assert.DoesNotContain("price_basis", months[0].Estimates.Keys);

        // Only the days after the first price: the 210 of each unit from before it are not a return.
        var close = Unit(new(2025, 12, 31));
        Assert.Equal(1210, Unit(first));
        Assert.Equal((close / 1210 - 1) * 100, months[1].ReturnPct!.Value, 10);
        Assert.Equal(1, months[1].Estimates["price_basis"]);
        Assert.Equal(december, months[1].Estimates["ledger_cost"]);
        Assert.Equal((Unit(End) / 1210 - 1) * 100, months[2].LinkedPct!.Value, 10);
        Assert.DoesNotContain("price_basis", months[2].Estimates.Keys);

        // Opening + restated cost + gain of the priced days = closing balance.
        Assert.Equal(2 * close, months[1].ClosingBalanceBrl);
        Assert.Equal(2 * close, 2000 + 2 * (1210 - 1000) + 2 * 1210 * months[1].ReturnPct!.Value / 100, 10);
        // The control return leaves it out too: the gain of the month over the balance weighted by day.
        Assert.Equal(2 * (close - 1210) * 100 / (2000 + 420m * 17 / 31), months[1].DietzPct!.Value, 10);
    }

    [Fact]
    public async Task ASaleOnTheDayOfTheFirstPriceDoesNotRealizeTheOldGainAsAReturn()
    {
        var first = new DateOnly(2025, 12, 15);
        var sale = Buy(Bond, "Tesouro") with { Id = "2", Date = "2025-12-15", Type = "Venda", Quantity = 1, TotalBrl = 1210 };
        var months = (await Build(first, Buy(Bond, "Tesouro"), sale)).Months;
        Assert.Equal((Unit(new(2025, 12, 31)) / 1210 - 1) * 100, months[1].ReturnPct!.Value, 10);

        var all = (await Build(first, Buy(Bond, "Tesouro"), sale with { Quantity = 2, TotalBrl = 2420 })).Months;
        Assert.Equal((0m, 0m), (all[1].ReturnPct, all[1].ClosingBalanceBrl));
    }

    [Fact]
    public async Task AnInstrumentOfTheReleaseKeepsItsOwnPricesAndReturn()
    {
        var release = new Dictionary<(string, DateOnly), decimal>
        {
            [(Bond, new(2025, 12, 1))] = 1100,
            [(Bond, Cutoff)] = 1300,
            [("PETR4", Cutoff)] = 10
        };
        var row = Buy(Bond, "Tesouro");
        var before = Market(Bought) with { DailyBrlPrices = release };
        var market = await TwrMarketRefresh.ExtendAsync(before, [row], null, default, new Clock());
        Assert.Same(before, market);
        market = await TwrMarketRefresh.ExtendAsync(before, [row], new OfflineQuoteProvider(), default, new Clock());

        Assert.Equal(release, market.DailyBrlPrices!.Where(p => p.Key.Day <= Cutoff).ToDictionary());
        Assert.Empty(market.UnreleasedPrices!);
        var months = DailyTwr.Build([row], End, market, new(0, 0, 0, 0, 0, [], [], []))!.Months;
        Assert.Equal(10m, months[1].ReturnPct!.Value, 10);
        Assert.All(months, m => Assert.DoesNotContain("price_basis", m.Estimates.Keys));
    }

    [Fact]
    public async Task ACurrentReleaseDoesNotHoldBackTheInstrumentsItNeverHad()
    {
        var yesterday = new DateOnly(2026, 1, 11);
        var market = Market(Bought) with { DailyBrlPrices = new Dictionary<(string, DateOnly), decimal> { [("PETR4", yesterday)] = 10 } };
        var result = await TwrMarketRefresh.ExtendAsync(market, [Buy(Bond, "Tesouro")], new OfflineQuoteProvider(), default, new Clock());
        Assert.Equal(1000m, result.DailyBrlPrices![(Bond, Bought)]);
    }

    [Fact]
    public async Task ABondWithCouponsIsPricedOnlyAfterTheRelease()
    {
        const string coupons = "TESOURO-IPCAJS45";
        var source = Market(Bought);
        var market = source with { DailyTreasuryPu = new Dictionary<string, IReadOnlyDictionary<DateOnly, double>> { [coupons] = source.DailyTreasuryPu![Bond] } };
        market = await TwrMarketRefresh.ExtendAsync(market, [Buy(coupons, "Tesouro")], new OfflineQuoteProvider(), default, new Clock());
        Assert.Equal(new DateOnly(2026, 1, 6), market.DailyBrlPrices!.Keys.Where(k => k.Symbol == coupons).Min(k => k.Day));

        var month = DailyTwr.Build([Buy(coupons, "Tesouro")], End, market, new(0, 0, 0, 0, 0, [], [], []))!.Months[^1];
        Assert.Equal((Unit(End) / Unit(new(2026, 1, 6)) - 1) * 100, month.ReturnPct!.Value, 10);
        Assert.Equal(1, month.Estimates["price_basis"]);
    }

    [Fact]
    public void ASplitBeforeTheFirstPriceKeepsTheRestatedOpeningInTheSameUnits()
    {
        PortfolioTransaction[] rows =
        [
            Buy("TEST3", "A\u00e7\u00f5es BR"),
            Buy("TEST3", "A\u00e7\u00f5es BR") with { Id = "2", Date = "2025-11-05", Type = "Desdobramento", Quantity = null, TotalBrl = 0, EventFactor = 2 }
        ];
        var market = new ConsolidationMarketContext(UnreleasedPrices: new HashSet<string> { "TEST3" },
            DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("TEST3", new(2025, 11, 5))] = 700, [("TEST3", new(2025, 11, 6))] = 770 });
        var month = DailyTwr.Build(rows, new(2025, 11, 6), market, new(0, 0, 0, 0, 0, [], [], []))!.Months.Single();
        Assert.Equal((10m, 3080m), (decimal.Round(month.ReturnPct!.Value, 10), month.ClosingBalanceBrl));
    }
}
