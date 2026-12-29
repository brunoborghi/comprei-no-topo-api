using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// The daily series exposes what the daily return already calculates. It never changes the return.
public class DailyWealthTests
{
    const string Owner = "owner";
    static readonly DividendsConsolidatedSummary NoIncome = new(0, 0, 0, 0, 0, [], [], []);

    static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    static IEnumerable<DateOnly> Range(DateOnly from, DateOnly to) =>
        Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays);
    static IEnumerable<DateOnly> Business(DateOnly from, DateOnly to) => Range(from, to).Where(FixedIncomeYieldEngine.IsBusinessDay);

    static PortfolioTransaction Row(string ticker, string day, double quantity, double amount, string type = "Compra",
        string assetClass = "Ações BR", double fees = 0, YieldCurveConfig? curve = null) =>
        new($"{ticker}-{day}-{type}", Owner, day, "Negociação", type, ticker, assetClass, quantity, amount / quantity,
            amount, fees, "Confirmado", "", YieldCurve: curve);

    static ConsolidationMarketContext Market(params (string Ticker, string Day, decimal Price)[] prices) =>
        new(DailyBrlPrices: prices.ToDictionary(p => (p.Ticker, D(p.Day)), p => p.Price));

    static DailyTwr Build(string end, ConsolidationMarketContext market, params PortfolioTransaction[] rows) =>
        DailyTwr.Build(rows, D(end), market, NoIncome)!;

    static WealthDay On(DailyTwr daily, string day) => Assert.Single(daily.Days!, d => d.Date == D(day));

    static void LastDayIsTheMonthlyClose(DailyTwr daily)
    {
        var open = daily.Months.Where(m => m.ClosingBalanceBrl.HasValue).ToList();
        Assert.Equal(open.Select(m => m.Month), daily.Days!.Select(d => d.Date.ToString("yyyy-MM")).Distinct());
        foreach (var month in open)
            Assert.Equal(month.ClosingBalanceBrl, daily.Days!.Last(d => d.Date.ToString("yyyy-MM") == month.Month).BalanceBrl);
        Assert.Equal(daily.Days!.Select(d => d.Date).Distinct().Order(), daily.Days!.Select(d => d.Date));
    }

    [Fact]
    public void LastDayOfEveryMonthIsTheMonthlyCloseIncludingWeekendsAndAdjustments()
    {
        // November ends on a Sunday, when only the coin has a price. December has a bank statement
        // on its last day and January ends with the balance shown in the overview.
        DateOnly start = D("2025-11-03"), end = D("2026-01-30");
        var prices = new Dictionary<(string, DateOnly), decimal>();
        foreach (var day in Range(start, end)) prices[("COIN", day)] = 100 + day.DayNumber - start.DayNumber;
        foreach (var day in Business(start, end)) prices[("SYNA3", day)] = 10 + (day.DayNumber % 7) / 3m;
        var curve = new YieldCurveConfig("pct_cdi", 100);
        var market = new ConsolidationMarketContext(DailyBrlPrices: prices,
            HistoricalDailyCdiPct: Business(start, end).ToDictionary(d => d, _ => 0.05),
            BankMarks: [new BankMark(Owner, "CDB-SYN", D("2025-12-31"), 1100, 1080, new string('0', 64))]);
        PortfolioTransaction[] rows =
        [
            Row("CDB-SYN", "2025-11-03", 1, 1000, assetClass: "Renda Fixa", curve: curve) with { Quantity = null, UnitPrice = null },
            Row("COIN", "2025-11-03", 1, 100, assetClass: "Cripto"),
            Row("SYNA3", "2025-11-03", 10, 100),
            Row("SYNA3", "2025-12-10", 5, 60)
        ];
        var position = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, Owner, rows)
            .Single(a => a.Ticker == "SYNA3") with
        { BalanceBrl = 222.22, Pricing = new("market", "2026-01-30", 222.22, 160, null, 0, null, []) };
        var daily = DailyTwr.Build(rows, end, market, NoIncome,
            closingPositions: new Dictionary<string, PortfolioAsset> { ["SYNA3"] = position })!;

        Assert.All(daily.Months, m => Assert.Empty(m.Blockers));
        Assert.NotNull(daily.ClosingAdjustmentsBrl);
        LastDayIsTheMonthlyClose(daily);
        Assert.Equal(D("2025-11-30"), daily.Days!.Last(d => d.Date.Month == 11).Date);
        Assert.Equal([D("2025-12-31"), end], daily.Days!.Where(d => d.Adjusted).Select(d => d.Date));
        // Another weekend adds nothing.
        Assert.DoesNotContain(daily.Days!, d => d.Date == D("2025-11-15") || d.Date == D("2025-12-25"));
    }

    [Fact]
    public void TheSeriesStaysOutOfTheReportAndOfItsRevision()
    {
        var market = Market(("SYNA3", "2024-01-30", 11), ("SYNA3", "2024-01-31", 12));
        var report = ObservedReturns.Build([Row("SYNA3", "2024-01-30", 10, 100)], [], D("2024-01-31"), market, NoIncome);
        Assert.Equal(2, report.DailyTwr!.Days!.Count);
        var json = JsonSerializer.Serialize(report, JsonSerializerOptions.Web);
        Assert.DoesNotContain("\"days\"", json);
        Assert.Null(JsonSerializer.Deserialize<ReturnReport>(json, JsonSerializerOptions.Web)!.DailyTwr!.Days);
    }

    [Fact]
    public void NetFlowIsPurchasesLessSalesAndNeverIncome()
    {
        var market = Market(("SYNA3", "2024-01-29", 10), ("SYNA3", "2024-01-30", 10), ("SYNA3", "2024-01-31", 10));
        var income = NoIncome with
        {
            Entries = [new("p", "2024-01-30", "2024-01-29", "SYNA3", "Ações BR", "Dividendo", 10, 1, "BRL", 1, 10, "s", "l", "Pago")]
        };
        var daily = DailyTwr.Build([Row("SYNA3", "2024-01-29", 10, 100, fees: 1), Row("SYNA3", "2024-01-31", 4, 40, "Venda", fees: 1)],
            D("2024-01-31"), market, income)!;
        Assert.Equal([101m, 0m, -39m], daily.Days!.Select(d => d.NetFlowBrl));
        Assert.Equal([100m, 100m, 60m], daily.Days!.Select(d => d.BalanceBrl));
        Assert.True(On(daily, "2024-01-30").ReturnIndex > On(daily, "2024-01-29").ReturnIndex);
    }

    [Fact]
    public void WeekendAppearsOnlyWithAFlowAndDaysWithoutAPositionNever()
    {
        // 2024-01-27 is a Saturday. Everything is sold on the 30th and the last day is empty.
        var market = Market(("SYNA3", "2024-01-26", 10), ("SYNA3", "2024-01-29", 10), ("SYNA3", "2024-01-30", 10));
        var daily = Build("2024-01-31", market, Row("SYNA3", "2024-01-26", 10, 100), Row("SYNA3", "2024-01-27", 1, 10),
            Row("SYNA3", "2024-01-30", 11, 110, "Venda"));
        Assert.Equal(["2024-01-26", "2024-01-27", "2024-01-29", "2024-01-30"], daily.Days!.Select(d => d.Date.ToString("yyyy-MM-dd")));
        // Saturday has no session, so its price is not an estimate. The day of the full sale is a real zero.
        Assert.All(daily.Days!, d => Assert.False(d.Estimated));
        Assert.Equal(0, daily.Days![^1].BalanceBrl);
        LastDayIsTheMonthlyClose(daily);
    }

    [Fact]
    public void ADayAtCostOrWithACarriedPriceIsEstimatedAndKeepsItsBalance()
    {
        var market = Market(("SYNA3", "2024-01-24", 11), ("SYNA3", "2024-01-26", 12));
        var daily = Build("2024-01-26", market, Row("SYNA3", "2024-01-23", 10, 100));
        Assert.Equal([(100m, true), (110m, false), (110m, true), (120m, false)], daily.Days!.Select(d => (d.BalanceBrl, d.Estimated)));
    }

    [Theory]
    [InlineData("Cripto", "BRL", "2024-01-27", true)]
    [InlineData("Cripto", "BRL", "2024-02-12", true)]
    // Carnival Monday: the exchange in dollars is open, the one in reais is not.
    [InlineData("Ações BR", "BRL", "2024-02-12", false)]
    [InlineData("Stocks", "USD", "2024-02-12", true)]
    [InlineData("Stocks", "USD", "2024-01-27", false)]
    public void ACarriedPriceIsAnEstimateOnlyInASessionOfItsOwnMarket(string assetClass, string currency, string day, bool estimated)
    {
        var market = Market(("SYNX", "2024-01-26", 10), ("SYNX", "2024-02-09", 10), ("OTHER3", day, 1)) with
        { DailyPtaxSales = Range(D("2024-01-25"), D("2024-02-12")).ToDictionary(d => d, _ => 5d) };
        var row = Row("SYNX", "2024-01-26", 10, 100, assetClass: assetClass) with { Currency = currency, ExternalId = "inv10:1" };
        var other = Row("OTHER3", day, 1, 1);
        Assert.Equal(estimated, On(Build(day, market, row, other), day).Estimated);
    }

    [Fact]
    public void TheFirstPriceOfAPositionAtCostAdjustsTheBalanceAndIsNotAFlow()
    {
        var market = Market(("SYNA3", "2024-01-25", 15)) with { UnreleasedPrices = new HashSet<string> { "SYNA3" } };
        var daily = Build("2024-01-25", market, Row("SYNA3", "2024-01-24", 10, 100));
        Assert.True(daily.Months[0].Estimates.ContainsKey("price_basis"));
        Assert.Equal((150m, 0m, false, true), (daily.Days![1].BalanceBrl, daily.Days[1].NetFlowBrl, daily.Days[1].Estimated, daily.Days[1].Adjusted));
        Assert.Equal(1, daily.Days[1].ReturnIndex);
    }

    [Fact]
    public void AContributionIsNotARise()
    {
        var market = Market(("SYNA3", "2024-01-22", 10), ("SYNA3", "2024-01-23", 8), ("SYNA3", "2024-01-24", 8), ("SYNA3", "2024-01-25", 7.6m));
        var held = Build("2024-01-25", market, Row("SYNA3", "2024-01-22", 10, 100));
        var doubled = Build("2024-01-25", market, Row("SYNA3", "2024-01-22", 10, 100), Row("SYNA3", "2024-01-24", 10, 80));
        var expected = new MaxDrawdown(-24, "2024-01-22", "2024-01-25", false, false);
        foreach (var daily in new[] { held, doubled })
        {
            var fall = WealthIndicators.From(daily).Drawdown!;
            Assert.Equal(expected, fall with { Pct = Math.Round(fall.Pct, 9) });
        }
        // The balance itself did peak on the day of the contribution.
        Assert.Equal(new WealthPeak(160, "2024-01-24", false), WealthIndicators.From(doubled).Peak);
        Assert.Equal(-5, WealthIndicators.From(doubled).FromPeakPct!.Value, 9);
        Assert.Equal(new WealthPeak(100, "2024-01-22", false), WealthIndicators.From(held).Peak);
    }

    [Fact]
    public void EstimatedPeakOrTroughSaysSo()
    {
        // The peak of the 23rd is only carried over to the 24th; the fall ends on a measured day.
        var market = Market(("SYNA3", "2024-01-22", 10), ("SYNA3", "2024-01-25", 9), ("OTHER3", "2024-01-23", 5));
        var daily = Build("2024-01-25", market, Row("SYNA3", "2024-01-22", 10, 100), Row("SYNA3", "2024-01-23", 10, 100));
        var indicators = WealthIndicators.From(daily);
        Assert.Equal(new WealthPeak(200, "2024-01-23", true), indicators.Peak);
        Assert.False(indicators.Drawdown!.Estimated);
        var open = Build("2024-01-24", Market(("SYNA3", "2024-01-23", 9)), Row("SYNA3", "2024-01-22", 10, 100));
        Assert.True(WealthIndicators.From(open).Drawdown!.Estimated);
    }

    [Fact]
    public void ABlockedMonthSplitsTheIndexAndTheWorstStretchWins()
    {
        // January falls 20%, February has no position, March falls 10% from a much lower level.
        var market = Market(("SYNA3", "2024-01-29", 10), ("SYNA3", "2024-01-30", 8), ("SYNA3", "2024-01-31", 8),
            ("SYNA3", "2024-03-01", 5), ("SYNA3", "2024-03-04", 4.5m));
        PortfolioTransaction[] rows = [Row("SYNA3", "2024-01-29", 10, 100), Row("SYNA3", "2024-01-31", 10, 80, "Venda"),
            Row("SYNA3", "2024-03-01", 10, 50)];
        var daily = Build("2024-03-04", market, rows);
        Assert.Equal(["no_exposure"], daily.Months[1].Blockers.Keys);
        Assert.DoesNotContain(daily.Days!, d => d.Date.Month == 2);
        LastDayIsTheMonthlyClose(daily);
        var fall = WealthIndicators.From(daily).Drawdown!;
        Assert.Equal(new MaxDrawdown(-20, "2024-01-29", "2024-01-30", false, true), fall with { Pct = Math.Round(fall.Pct, 9) });
    }

    [Fact]
    public void AMonthThatCannotBeCalculatedLeavesNoDayAndNoCurrentDistance()
    {
        var market = Market(("SYNA3", "2024-01-30", 10), ("SYNA3", "2024-01-31", 9), ("SYNA3", "2024-02-01", 9));
        var daily = Build("2024-02-02", market, Row("SYNA3", "2024-01-30", 10, 100), Row("SYNA3", "2024-02-02", 50, 450, "Venda"));
        Assert.Contains("oversold", daily.Months[1].Blockers.Keys);
        Assert.Equal(2, daily.Days!.Count);
        var indicators = WealthIndicators.From(daily);
        Assert.NotNull(indicators.Peak);
        Assert.True(indicators.Drawdown!.Partial);
        Assert.Null(indicators.FromPeakPct);
    }

    [Fact]
    public void NoFallIsZeroAndNoSeriesIsAbsent()
    {
        var market = Market(("SYNA3", "2024-01-30", 10), ("SYNA3", "2024-01-31", 11));
        var rising = WealthIndicators.From(Build("2024-01-31", market, Row("SYNA3", "2024-01-30", 10, 100)));
        Assert.Equal(0, rising.Drawdown!.Pct);
        Assert.Equal(0, rising.FromPeakPct);
        var blocked = Build("2024-01-31", market, Row("SYNA3", "2024-01-30", 10, 100, "Venda"));
        Assert.Empty(blocked.Days!);
        Assert.Equal(new WealthIndicators(null, null, null), WealthIndicators.From(blocked));
    }

    [Fact]
    public void TheSummaryCarriesTheThreeIndicatorsAndAnOldReportAddsNone()
    {
        var market = Market(("SYNA3", "2024-01-30", 10), ("SYNA3", "2024-01-31", 9));
        var rows = new[] { Row("SYNA3", "2024-01-30", 10, 100) };
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], D("2024-01-31"), market);
        Assert.Equal(new WealthPeak(100, "2024-01-30", false), summary.WealthPeak);
        Assert.Equal(-10, summary.MaxDrawdown!.Pct, 9);
        Assert.Equal(-10, summary.FromPeakPct!.Value, 9);
        var stored = summary.Returns! with { DailyTwr = summary.Returns.DailyTwr! with { Days = null } };
        var old = ObservedReturns.Project(summary with { WealthPeak = null, MaxDrawdown = null, FromPeakPct = null }, stored);
        Assert.Null(old.WealthPeak);
        var json = JsonSerializer.Serialize(old, JsonSerializerOptions.Web);
        foreach (var field in new[] { "wealthPeak", "maxDrawdown", "fromPeakPct", "wealthDailyUnavailable" })
            Assert.DoesNotContain(field, json);
    }
}
