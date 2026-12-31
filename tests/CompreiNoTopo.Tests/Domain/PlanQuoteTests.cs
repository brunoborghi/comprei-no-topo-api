using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// Quotes are the published closing values of the plan profiles, the same for every
// participant. Contribution amounts are synthetic.
public class PlanQuoteTests
{
    const string Agr = "PREV-IFM-B3-AGR", Cons = "PREV-IFM-B3-CONS", Class = "Previdência / Outros";
    static readonly DividendsConsolidatedSummary NoIncome = new(0, 0, 0, 0, 0, [], [], []);

    static readonly (string Ticker, int Year, int Month, decimal Quote)[] Published =
    [
        (Agr,2025,12,44.1764m), (Agr,2026,1,45.8539m), (Agr,2026,2,46.5959m), (Agr,2026,3,46.2672m),
        (Agr,2026,4,46.7196m), (Agr,2026,5,46.4354m), (Agr,2026,6,46.5766m), (Agr,2026,7,47.1504m),
        (Cons,2026,7,48.4770m), (Cons,2026,8,49.0050m), (Cons,2026,9,49.5930m), (Cons,2026,10,49.9856m),
        (Cons,2026,11,50.5320m)
    ];

    static DateOnly Close(int year, int month) => new DateOnly(year, month, 1).AddMonths(1).AddDays(-1);
    static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd");
    static decimal Quote(string ticker, int year, int month) =>
        Published.Single(q => q.Ticker == ticker && q.Year == year && q.Month == month).Quote;

    static ConsolidationMarketContext Market(DateOnly asOf, Func<(string Ticker, int Year, int Month, decimal Quote), bool>? keep = null) => new(
        AsOfDate: asOf,
        // The daily series needs at least one market price to run. This one is unrelated.
        DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("UNRELATED", asOf)] = 1 },
        PlanQuotes: Published.Where(q => keep?.Invoke(q) != false)
            .ToDictionary(q => (q.Ticker, Close(q.Year, q.Month)), q => q.Quote));

    static PortfolioTransaction Contribution(string ticker, int year, int month, decimal amount = 500)
    {
        var quote = Quote(ticker, year, month);
        return new($"c-{ticker}-{year}-{month}", "owner", Iso(Close(year, month)), "Fluxo externo", "Aporte", ticker, Class,
            (double)decimal.Round(amount / quote, 4), (double)quote, (double)amount, 0, "Confirmado", "",
            ExternalId: $"ifm:{ticker}:{year}-{month:D2}");
    }

    // Seven months in the aggressive profile, a switch at the July close, then the conservative one.
    static List<PortfolioTransaction> Book()
    {
        var rows = new List<PortfolioTransaction> { Contribution(Agr, 2025, 12, 1000) };
        for (var month = 1; month <= 6; month++) rows.Add(Contribution(Agr, 2026, month));
        var units = rows.Sum(t => (decimal)t.Quantity!.Value);
        var value = decimal.Round(units * Quote(Agr, 2026, 7), 2);
        rows.Add(Contribution(Cons, 2026, 7));
        rows.Add(new("x-out", "owner", "2026-08-01", "Conversão", "Venda", Agr, Class, (double)units,
            (double)Quote(Agr, 2026, 7), (double)value, 0, "Confirmado", "", ExternalId: "ifm:switch:out"));
        rows.Add(new("x-in", "owner", "2026-08-01", "Conversão", "Compra", Cons, Class,
            (double)decimal.Round(value / Quote(Cons, 2026, 7), 4), (double)Quote(Cons, 2026, 7), (double)value, 0,
            "Confirmado", "", ExternalId: "ifm:switch:in"));
        for (var month = 8; month <= 11; month++) rows.Add(Contribution(Cons, 2026, month));
        return rows;
    }

    static decimal Change(string ticker, int year, int month, string? from = null)
    {
        var before = new DateOnly(year, month, 1).AddMonths(-1);
        return (Quote(ticker, year, month) / Quote(from ?? ticker, before.Year, before.Month) - 1) * 100;
    }

    [Fact]
    public void DailyReturnFollowsTheQuoteAcrossContributionsAndAProfileSwitch()
    {
        var end = Close(2026, 11);
        var daily = DailyTwr.Build(Book().OrderBy(t => t.Date, StringComparer.Ordinal).ToList(), end, Market(end), NoIncome)!;

        Assert.All(daily.Months, m => Assert.Empty(m.Blockers));
        var months = daily.Months.ToDictionary(m => m.Month, m => m.ReturnPct!.Value);
        // The first contribution enters at the close and earns nothing in its own month.
        Assert.Equal(0m, months["2025-12"]);
        Assert.Equal(Change(Agr, 2026, 1), months["2026-01"], 3);
        Assert.Equal(Change(Agr, 2026, 6), months["2026-06"], 3);
        // July still belongs to the old profile, although its contribution buys the new one.
        Assert.Equal(Change(Agr, 2026, 7), months["2026-07"], 3);
        Assert.Equal(Change(Cons, 2026, 8), months["2026-08"], 3);
        Assert.Equal(Change(Cons, 2026, 11), months["2026-11"], 3);
        // The figure the plan reports for this path in 2026.
        Assert.Equal(11.26m, decimal.Round(daily.Months[^1].LinkedPct!.Value, 2));
        // Every close has its quote, so the quote carried between them changes no month.
        Assert.All(daily.Months, m => Assert.Equal((1, false), (m.Evidence["monthly_quote"], m.Estimates.ContainsKey("monthly_quote"))));
        Assert.DoesNotContain("conversion_mark", daily.Months.Single(m => m.Month == "2026-08").Estimates.Keys);
    }

    [Fact]
    public void AMissingClosingQuoteIsAnEstimateInItsMonthAndInTheNext()
    {
        string[] Estimated(DateOnly end, Func<(string Ticker, int Year, int Month, decimal Quote), bool>? keep = null)
        {
            var rows = Book().Where(t => string.CompareOrdinal(t.Date, Iso(end)) <= 0).OrderBy(t => t.Date, StringComparer.Ordinal).ToList();
            return [.. DailyTwr.Build(rows, end, Market(end, keep), NoIncome)!.Months
                .Where(m => m.Estimates.ContainsKey("monthly_quote")).Select(m => m.Month)];
        }
        Assert.Equal(["2026-09", "2026-10"], Estimated(Close(2026, 11), q => (q.Ticker, q.Month) != (Cons, 9)));
        // The quote of the month in course is still to come.
        Assert.Equal(["2026-12"], Estimated(new DateOnly(2026, 12, 28)));
    }

    [Fact]
    public void PositionIsUnitsTimesTheLatestQuote()
    {
        var end = new DateOnly(2026, 12, 28);
        var rows = Book();
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: Market(end));

        var asset = Assert.Single(assets);
        Assert.Equal(Cons, asset.Ticker);
        var units = rows.Where(t => t.Ticker == Cons).Sum(t => (decimal)t.Quantity!.Value);
        Assert.Equal((double)decimal.Round(units * 50.5320m, 2), asset.BalanceBrl, 2);
        Assert.Equal("plan_quote", asset.Pricing!.Method);
        Assert.Equal("2026-11-30", asset.Pricing.AsOf);
        Assert.Null(asset.Pricing.Reason);
        Assert.Null(asset.Pricing.EstimatedAfter);
        Assert.Equal("plan_quote", asset.ProfitabilityMethod);
        Assert.Equal(Math.Round((double)(50.5320m / 48.4770m - 1) * 100, 2), asset.ProfitabilityPct);
    }

    [Fact]
    public void ContributionWithoutAQuoteCountsAtFaceValue()
    {
        var end = new DateOnly(2026, 12, 28);
        var rows = Book();
        var before = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: Market(end)).Single();
        rows.Add(new("pending", "owner", "2026-12-15", "Fluxo externo", "Aporte", Cons, Class, null, null, 800, 0, "Confirmado", ""));

        var after = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: Market(end)).Single();
        Assert.Equal(before.BalanceBrl + 800, after.BalanceBrl, 2);
        Assert.Equal(before.InvestedBrl + 800, after.InvestedBrl, 2);
        Assert.Equal(before.Quantity, after.Quantity);

        var daily = DailyTwr.Build(rows.OrderBy(t => t.Date, StringComparer.Ordinal).ToList(), end, Market(end), NoIncome)!;
        Assert.Empty(daily.Months[^1].Blockers);
        Assert.Equal(0m, daily.Months[^1].ReturnPct);
        Assert.Equal((decimal)after.BalanceBrl, decimal.Round(daily.Months[^1].PerformanceBalanceBrl!.Value, 2));
    }

    [Fact]
    public void MissingQuoteWithholdsTheBalanceAndAnOldQuoteIsMarkedAsCarried()
    {
        var rows = new List<PortfolioTransaction> { Contribution(Cons, 2026, 10), Contribution(Cons, 2026, 11) };

        // The ticker is known to be unitized, but nothing was published up to the valuation date.
        var early = new DateOnly(2026, 9, 15);
        var first = rows.Take(1).Select(t => t with { Date = "2026-09-10" }).ToList();
        var withheld = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", first,
            marketContext: Market(early, q => Close(q.Year, q.Month) > early)).Single();
        Assert.Equal("missing_quote", withheld.Pricing!.Reason);
        Assert.Equal(0, withheld.BalanceBrl);
        Assert.Equal("unavailable", withheld.ProfitabilityMethod);

        // November published in December is current through January, and stale in February.
        var january = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: Market(new(2027, 1, 5))).Single();
        Assert.Null(january.Pricing!.EstimatedAfter);
        var february = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: Market(new(2027, 2, 1))).Single();
        Assert.Equal("2026-11-30", february.Pricing!.EstimatedAfter);
        Assert.Null(february.Pricing.Reason);
        Assert.True(february.BalanceBrl > 0);
    }

    [Fact]
    public void MonthlySeriesUsesTheQuoteAndLeavesAnUnquotedMonthMissing()
    {
        var end = new DateOnly(2026, 12, 28);
        var rows = new List<PortfolioTransaction>
            { Contribution(Cons,2026,8,1000), Contribution(Cons,2026,9), Contribution(Cons,2026,10), Contribution(Cons,2026,11) };
        var market = Market(end);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows, marketContext: market);
        var report = ObservedReturns.Build(rows, assets, end, market, NoIncome);

        var points = report.Instruments.Single(s => s.Key == Cons).Points.ToDictionary(p => p.Input.Month);
        Assert.Equal("plan_quote", points["2026-09"].Input.Source);
        // A contribution at the close carries no weight, so the monthly figure is the quote change.
        Assert.Equal(Change(Cons, 2026, 9), points["2026-09"].ReturnPct!.Value, 3);
        Assert.Equal(Change(Cons, 2026, 11), points["2026-11"].ReturnPct!.Value, 3);
        Assert.Null(points["2026-12"].Input.Balance);
        Assert.Equal("missing_close", points["2026-12"].Gap);
    }

    [Fact]
    public void PensionWithoutPlanQuotesKeepsTheLegacyValuation()
    {
        var end = new DateOnly(2026, 12, 28);
        var rows = new[] { Contribution(Cons, 2026, 10), Contribution(Cons, 2026, 11) }
            .Select(t => t with { YieldCurve = new YieldCurveConfig("prefixado", 10, "Prefixado") }).ToList();
        var baseline = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows,
            marketContext: new ConsolidationMarketContext(AsOfDate: end)).Single();
        // Quotes of another profile do not make this ticker unitized.
        var legacy = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", rows,
            marketContext: Market(end, q => q.Ticker == Agr)).Single();

        Assert.Equal("curve", legacy.Pricing!.Method);
        Assert.Null(legacy.Pricing.Reason);
        Assert.True(legacy.BalanceBrl > 1000);
        Assert.Equal(baseline.BalanceBrl, legacy.BalanceBrl);
        Assert.Equal(baseline.ProfitabilityMethod, legacy.ProfitabilityMethod);
        Assert.Equal(baseline.ProfitabilityPct, legacy.ProfitabilityPct);
    }
}
