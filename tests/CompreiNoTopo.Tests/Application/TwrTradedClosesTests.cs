using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

/// The closes of B3 as they were traded, in the daily return and in the balance of each day.
public sealed class TwrTradedClosesTests
{
    private static readonly DateOnly Bought = new(2025, 11, 3), Cutoff = new(2025, 12, 5), End = new(2026, 1, 9);

    // Monday the 12th in Brazil.
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 12, 15, 0, 0, TimeSpan.Zero);
    }

    private static IEnumerable<DateOnly> Sessions(DateOnly from, DateOnly to) =>
        Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).Where(d => TradingSessions.Fallback.On(d) != null);

    /// The price as traded: 100 plus 1 a day, and half of it from the split on.
    private static double Traded(DateOnly day, DateOnly? split) =>
        (100 + day.DayNumber - Bought.DayNumber) / (day >= split ? 2d : 1d);

    /// The network has the candles restated for the split, and the store the closes as traded.
    private sealed class Source(DateOnly? split, DateOnly? storedUntil) : OfflineQuoteProvider
    {
        public int Calls;

        public override Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<CandleResponsePayload?>(new(symbol, symbol, "", "B3", "BRL", null, null, null, null, null, range, interval, false,
                [.. Sessions(Bought, End).Select(d =>
                {
                    var close = Traded(d, split) / (split is { } day && d < day ? 2 : 1);
                    return new CandleBar(new DateTimeOffset(d.ToDateTime(new(3, 0)), TimeSpan.Zero).ToUnixTimeSeconds(), close, close, close, close, 1);
                })], ""));
        }

        public override Task<TradedCloses?> GetTradedClosesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct) => Task.FromResult(storedUntil is not { } until ? null
            : new TradedCloses(tickers.ToDictionary(t => t, IReadOnlyDictionary<DateOnly, double> (_) => Sessions(Bought, until).ToDictionary(d => d, d => Traded(d, split))),
                TradingSessions.Fallback));

    }

    private static PortfolioTransaction Buy(string ticker = "PETR4") =>
        new(ticker, "a", "2025-11-03", "Negociação", "Compra", ticker, "Ações BR", 10, 100, 1000, 0, "Confirmado", "");

    private static PortfolioTransaction Split(DateOnly day, string ticker = "PETR4") =>
        Buy(ticker) with { Id = "s", Date = day.ToString("yyyy-MM-dd"), Type = "Desdobramento", Quantity = null, TotalBrl = 0, EventFactor = 2 };

    /// A release with the ticker until the cutoff, or with another one only.
    private static ConsolidationMarketContext Release(bool has) => new(DailyBrlPrices: has
        ? Sessions(Bought, Cutoff).ToDictionary(d => ("PETR4", d), d => (decimal)Traded(d, null))
        : new Dictionary<(string, DateOnly), decimal> { [("VALE3", Cutoff)] = 10 });

    private static async Task<(DailyTwr Daily, Source Source)> Build(bool released, DateOnly? split, DateOnly? storedUntil, params PortfolioTransaction[] rows)
    {
        var source = new Source(split, storedUntil);
        var market = await TwrMarketRefresh.ExtendAsync(Release(released), rows, source, default, new Clock());
        return (DailyTwr.Build(rows, End, market, new(0, 0, 0, 0, 0, [], [], []))!, source);
    }

    [Fact]
    public async Task WithoutALaterSplitNoReturnChanges()
    {
        var (before, network) = await Build(true, null, null, Buy());
        var (after, store) = await Build(true, null, End, Buy());
        Assert.Equal(before.Months.Select(m => (m.Month, m.ReturnPct, m.LinkedPct, m.DietzPct, m.ClosingBalanceBrl)),
            after.Months.Select(m => (m.Month, m.ReturnPct, m.LinkedPct, m.DietzPct, m.ClosingBalanceBrl)));
        Assert.Equal((1, 0), (network.Calls, store.Calls));
    }

    [Fact]
    public async Task TheDaysBeforeASplitHaveTheBalanceTheyHadAndTheSplitIsNotAReturn()
    {
        var split = new DateOnly(2025, 12, 15);
        var (daily, _) = await Build(true, split, End, Buy(), Split(split));
        // 10 shares until the split and 20 from it, always at the price of the day: the return is the one of the price alone.
        var closes = new[] { new DateOnly(2025, 11, 28), new DateOnly(2025, 12, 30), End }.Select(d => (decimal)Traded(d, null)).ToArray();
        Assert.Equal([closes[0] * 10, closes[1] * 10, closes[2] * 10], daily.Months.Select(m => m.ClosingBalanceBrl!.Value));
        Assert.Equal((double)(closes[1] / closes[0] - 1) * 100, (double)daily.Months[1].ReturnPct!.Value, 8);
        Assert.Equal((double)(closes[2] / closes[1] - 1) * 100, (double)daily.Months[2].ReturnPct!.Value, 8);
    }

    [Fact]
    public async Task ATickerTheReleaseNeverHadIsPricedSinceThePurchase()
    {
        var split = new DateOnly(2025, 12, 15);
        var (before, _) = await Build(false, split, null, Buy(), Split(split));
        Assert.Contains("ledger_cost", before.Months[0].Estimates.Keys);

        var (after, _) = await Build(false, split, End, Buy(), Split(split));
        Assert.All(after.Months, m => Assert.DoesNotContain("ledger_cost", m.Estimates.Keys));
        Assert.Equal((decimal)Traded(new(2025, 11, 28), null) * 10, after.Months[0].ClosingBalanceBrl);
    }

    [Fact]
    public async Task OnlyTheDaysAfterTheStoredOnesAreAskedOfTheNetwork()
    {
        var until = new DateOnly(2026, 1, 7);
        var (_, source) = await Build(true, null, until, Buy());
        Assert.Equal(1, source.Calls);
        var market = await TwrMarketRefresh.ExtendAsync(Release(true), [Buy()], new Source(new(2025, 12, 15), until), default, new Clock());
        // The candle of the 28th of November is halved: the stored close is the one that stays.
        Assert.Equal((decimal)Traded(new(2025, 12, 8), null), market.DailyBrlPrices![("PETR4", new(2025, 12, 8))]);
        Assert.Contains(("PETR4", End), market.DailyBrlPrices.Keys);
    }

    [Fact]
    public async Task ADayWithoutASessionInTheExchangeIsNotAMissingPrice()
    {
        // The banks open on the 24th and on the 31st of December, and the exchange does not.
        var (before, _) = await Build(true, null, null, Buy());
        var (after, _) = await Build(true, null, End, Buy());
        Assert.Equal(2, before.Months[1].Estimates["carried_price"]);
        Assert.DoesNotContain("carried_price", after.Months[1].Estimates.Keys);
    }
}
