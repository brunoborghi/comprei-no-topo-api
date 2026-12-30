using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// The daily series picks fixed income by its contract. The name of the product decides nothing.
public class DailyTwrContractTests
{
    const string Owner = "owner";
    static readonly DateOnly Start = new(2026, 1, 5), Mid = new(2026, 6, 15), End = new(2026, 11, 30);
    static readonly DividendsConsolidatedSummary NoIncome = new(0, 0, 0, 0, 0, [], [], []);

    static readonly Dictionary<DateOnly, double> Cdi = Enumerable.Range(0, End.DayNumber - Start.DayNumber + 1)
        .Select(Start.AddDays).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => 0.05);
    static readonly Dictionary<(int, int), double> Ipca = Enumerable.Range(1, 11).ToDictionary(m => (2026, m), _ => 0.4);

    static ConsolidationMarketContext Market(params CustomProduct[] products) => new(AsOfDate: End,
        HistoricalDailyCdiPct: Cdi, HistoricalMonthlyIpcaPct: Ipca,
        // The series needs one market price to run. A priced bond is marked to it.
        DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("UNRELATED", End)] = 1, [("DEB-P", End)] = 1100 },
        Products: products.Length == 0 ? null : products);

    static PortfolioTransaction Row(string ticker, DateOnly day, double amount, YieldCurveConfig? curve = null,
        string? product = null, string type = "Compra", double? quantity = null) =>
        new($"{ticker}-{day:yyyyMMdd}-{type}", Owner, day.ToString("yyyy-MM-dd"), "Negociação", type, ticker, "Renda Fixa",
            quantity, quantity is null ? null : amount / quantity, amount, 0, "Confirmado", "",
            CustomProductId: product, YieldCurve: curve);

    static DailyTwr Series(IEnumerable<PortfolioTransaction> rows, ConsolidationMarketContext? market = null) =>
        DailyTwr.Build(rows.OrderBy(r => r.Date, StringComparer.Ordinal).ToList(), End, market ?? Market(), NoIncome)!;

    static double Linked(DailyTwr series) => (double)series.Months[^1].LinkedPct!.Value;
    static bool Flagged(DailyTwr series, string flag) => series.Months.Any(m => m.Estimates.ContainsKey(flag));
    static IEnumerable<string> Blockers(DailyTwr series) => series.Months.SelectMany(m => m.Blockers.Keys).Distinct();

    static double Engine(YieldCurveConfig curve, params (DateOnly Day, double Amount)[] deposits) =>
        FixedIncomeYieldEngine.ComputeDetailedAccrual(deposits.Select(d => Row("X", d.Day, d.Amount, curve)).ToList(),
            curve, End, historicalDailyCdiPct: Cdi, historicalMonthlyIpcaPct: Ipca).TwrProfitabilityPct;

    [Fact]
    public void ABankDepositByAnyNameReturnsWhatTheSameContractReturnsAsRdb()
    {
        var curve = new YieldCurveConfig("pct_cdi", 110);
        PortfolioTransaction[] Book(string ticker) =>
            [Row(ticker, Start, 1000, curve), Row(ticker, Mid, 4000, curve), Row(ticker, Mid.AddDays(30), 500, curve, type: "Venda")];

        var rdb = Series(Book("RDB-X"));
        Assert.Empty(Blockers(rdb));
        foreach (var name in new[] { "CDB-X", "LCA-X", "LF-QUALQUER" })
        {
            var other = Series(Book(name));
            Assert.Empty(Blockers(other));
            Assert.Equal(rdb.Months.Select(m => m.ReturnPct), other.Months.Select(m => m.ReturnPct));
            Assert.Equal(rdb.Months.Select(m => m.ClosingBalanceBrl), other.Months.Select(m => m.ClosingBalanceBrl));
            Assert.True(Flagged(other, "contract_curve"));
            Assert.False(Flagged(other, "ledger_cost"));
        }
    }

    [Fact]
    public void ABankStatementReplacesTheCurveValueOfAnyContract()
    {
        var curve = new YieldCurveConfig("pct_cdi", 110);
        var rows = new[] { Row("CDB-X", Start, 1000, curve) };
        var accrued = Series(rows);
        var mark = new BankMark(Owner, "CDB-X", End, 1500, 1400, new string('0', 64));
        var marked = Series(rows, Market() with { BankMarks = [mark] });
        Assert.Empty(Blockers(marked));
        Assert.Equal(1500m, marked.Months[^1].ClosingBalanceBrl);
        Assert.True(marked.Months[^1].Evidence.ContainsKey("bank_statement"));
        Assert.False(Flagged(marked, "bank_statement"));
        Assert.All(accrued.Months, m => Assert.Empty(m.Evidence));
        // Up to the day before the statement the curve is what it was.
        Assert.Equal(accrued.Months[^2].ClosingBalanceBrl, marked.Months[^2].ClosingBalanceBrl);
        // A statement of another paper or of another owner says nothing here.
        foreach (var stray in new[] { mark with { Symbol = "CDB-Y" }, mark with { Owner = "other" } })
            Assert.Equal(accrued.Months[^1].ClosingBalanceBrl, Series(rows, Market() with { BankMarks = [stray] }).Months[^1].ClosingBalanceBrl);
    }

    [Theory]
    [InlineData("pct_cdi", 110)]
    [InlineData("cdi_plus", 2)]
    [InlineData("prefixado", 12)]
    [InlineData("ipca_plus", 6)]
    public void EveryCurveAccruesAsTheValuationEngineDoesAndADepositIsNotReturn(string type, double rate)
    {
        var curve = new YieldCurveConfig(type, rate);
        var single = Series([Row("LF-A", Start, 1000, curve)]);
        Assert.Empty(Blockers(single));
        Assert.All(single.Months, m => Assert.True(m.ReturnPct > 0));
        Assert.Equal(Engine(curve, (Start, 1000)), Linked(single), 1);
        Assert.False(Flagged(single, "estimated_ipca"));

        var topped = Series([Row("LF-A", Start, 1000, curve), Row("LF-A", Mid, 9000, curve)]);
        Assert.Empty(Blockers(topped));
        // Nine times the balance arrives and the return barely moves. As with an RDB today, a deposit
        // enters the day's basis and starts to accrue the day after, which costs that one day.
        Assert.InRange(Linked(single) - Linked(topped), 0, 0.1);
    }

    [Fact]
    public void TheProductSuppliesTheTermsOfARowThatHasNone()
    {
        var rows = new[] { Row("LF-A", Start, 1000, product: "p1") };
        var product = new CustomProduct("p1", Owner, "LF-A", "Letra A", "Letra financeira", "Banco", "prefixado", 12);

        // As before: fixed income with no terms and no units cannot enter the series.
        Assert.Contains("missing_units", Blockers(Series(rows)));
        Assert.Contains("missing_units", Blockers(Series(rows, Market(product with { Code = "LF-B" }))));
        Assert.Contains("missing_units", Blockers(Series(rows, Market(product with { OwnerId = "other" }))));

        var priced = Series(rows, Market(product));
        Assert.Empty(Blockers(priced));
        Assert.Equal(Linked(Series([Row("LF-A", Start, 1000, new("prefixado", 12))])), Linked(priced), 9);
    }

    [Fact]
    public void WhatIsNotAContractCurveKeepsItsPath()
    {
        var curve = new YieldCurveConfig("prefixado", 12);

        // Units and a market price: marked to market, whatever the contract says.
        var bond = Series([Row("DEB-P", Start, 1000, curve, quantity: 1)]);
        Assert.Empty(Blockers(bond));
        Assert.False(Flagged(bond, "contract_curve"));
        Assert.Equal(1100, bond.Months[^1].ClosingBalanceBrl);

        // An RDB still needs its own percentage of the CDI on every row.
        Assert.Contains("rdb_curve", Blockers(Series([Row("RDB-X", Start, 1000, curve)])));
        Assert.Contains("rdb_curve", Blockers(Series([Row("RDB-X", Start, 1000, product: "p1")],
            Market(new CustomProduct("p1", Owner, "RDB-X", "RDB", "RDB", "Banco", "pct_cdi", 100)))));

        // Another class is not fixed income because it carries a curve.
        var other = Series([Row("ABC3", Start, 1000, curve) with { AssetClass = "Ações BR" }]);
        Assert.Contains("missing_units", Blockers(other));
    }

    [Fact]
    public void TwoSetsOfTermsOnOnePositionBlockAndAMissingIndexIsFlagged()
    {
        var conflict = Series([Row("LF-A", Start, 1000, new("prefixado", 12)), Row("LF-A", Mid, 1000, new("prefixado", 13))]);
        Assert.Contains("curve_conflict", Blockers(conflict));

        // Redeemed in full, the ticker may open again on other terms.
        var reopened = Series([Row("LF-A", Start, 1000, new("prefixado", 0)), Row("LF-A", Mid, 1000, new("prefixado", 0), type: "Venda"),
            Row("LF-A", Mid.AddDays(30), 1000, new("prefixado", 13))]);
        Assert.Empty(Blockers(reopened));

        var market = Market() with { HistoricalMonthlyIpcaPct = Ipca.Where(p => p.Key.Item2 < 11).ToDictionary() };
        var estimated = Series([Row("LF-A", Start, 1000, new("ipca_plus", 6))], market);
        Assert.Empty(Blockers(estimated));
        Assert.True(estimated.Months[^1].Estimates.ContainsKey("estimated_ipca"));
        Assert.False(estimated.Months[0].Estimates.ContainsKey("estimated_ipca"));

        // The last published rate is from Thursday: Friday is missing. The current day, Monday, does not count.
        var late = Market() with { HistoricalDailyCdiPct = Cdi.Where(p => p.Key <= End.AddDays(-4)).ToDictionary() };
        var carried = Series([Row("LF-A", Start, 1000, new("cdi_plus", 2))], late);
        Assert.True(carried.Months[^1].Estimates.ContainsKey("carried_cdi"));
        Assert.NotEmpty(carried.Months[^1].MissingCdiDates);
    }
}
