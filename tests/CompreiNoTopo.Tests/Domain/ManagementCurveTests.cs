using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// In the monthly series fixed income is valued on its contract or left out. Never at cost.
public class ManagementCurveTests
{
    static readonly DateOnly Start = new(2025, 1, 1), End = new(2025, 3, 31);
    static readonly Dictionary<string, double> Flat = new() { ["2025-01"] = 10, ["2025-02"] = 10, ["2025-03"] = 10 };
    static readonly Dictionary<string, double> Rising = new() { ["2025-01"] = 11, ["2025-02"] = 11, ["2025-03"] = 11 };

    static readonly Dictionary<DateOnly, double> Cdi = Enumerable.Range(0, End.DayNumber - Start.DayNumber + 1)
        .Select(Start.AddDays).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => 0.05);

    static PortfolioTransaction Share(double amount = 100) =>
        new("ABC3", "owner", "2025-01-01", "Negociação", "Compra", "ABC3", "Ações BR", 10, amount / 10, amount, 0, "Confirmado", "");

    static PortfolioTransaction Deposit(string ticker, YieldCurveConfig? curve, double amount = 900, string cls = "Renda Fixa") =>
        new(ticker, "owner", "2025-01-01", "Negociação", "Compra", ticker, cls, null, null, amount, 0, "Confirmado", "",
            YieldCurve: curve);

    static ReturnReport Build(PortfolioTransaction[] rows, Dictionary<string, double> prices,
        Dictionary<(int, int), double>? ipca = null) =>
        PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [],
            marketContext: new ConsolidationMarketContext(AsOfDate: End, HistoricalDailyCdiPct: Cdi, HistoricalMonthlyIpcaPct: ipca,
                MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>> { ["ABC3"] = prices },
                CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ABC3"] = [] },
                RawCloseBasis: true)).Returns!;

    static ReturnSeries Instrument(ReturnReport report, string key) => report.Instruments.Single(s => s.Key == key);

    [Fact]
    public void AContractByAnyNameIsValuedOnItsCurve()
    {
        var report = Build([Share(), Deposit("LF-A", new("prefixado", 12))], Flat);
        Assert.All(Instrument(report, "LF-A").Points, p => Assert.Equal("contract_curve", p.Input.Source));
        Assert.All(report.ManagementScope!.Months, m =>
        {
            Assert.Equal((2, 0), (m.Instruments, m.DeferredRdb));
            Assert.Empty(m.Blockers);
            Assert.True(m.ReturnPct > 0);
            Assert.False(m.Estimates.ContainsKey("ledger_cost"));
        });
    }

    [Fact]
    public void InflationLinkedContractsAccrueAndTheUnpublishedMonthIsAnEstimate()
    {
        var curve = new YieldCurveConfig("ipca_plus", 6);
        var published = new Dictionary<(int, int), double> { [(2025, 1)] = 0.4, [(2025, 2)] = 0.4 };
        var report = Build([Share(), Deposit("DEB-I", curve)], Flat, published);
        var points = Instrument(report, "DEB-I").Points;
        Assert.All(points, p => Assert.Equal("contract_curve", p.Input.Source));
        Assert.True(points[0].Input.Balance > 900 && points[2].Input.Balance > points[1].Input.Balance);
        Assert.Equal([false, false, true], points.Select(p => p.Input.Estimate == "estimated_ipca"));
        var months = report.ManagementScope!.Months;
        Assert.All(months, m => Assert.Equal((2, 0), (m.Instruments, m.DeferredRdb)));
        Assert.True(months[2].Estimates.ContainsKey("estimated_ipca"));
        Assert.False(months[0].Estimates.ContainsKey("estimated_ipca"));

        // A hole before the last published month is missing data, not an estimate. No index at all is the same.
        foreach (var index in new[] { new Dictionary<(int, int), double> { [(2025, 1)] = 0.4, [(2025, 3)] = 0.4 }, [] })
        {
            var broken = Build([Share(), Deposit("DEB-I", curve)], Rising, index);
            Assert.Contains(Instrument(broken, "DEB-I").Points, p => p.Input.Balance == null);
            Assert.All(broken.ManagementScope!.Months, m => Assert.Equal((1, 1), (m.Instruments, m.DeferredRdb)));
        }
    }

    [Fact]
    public void FixedIncomeWithoutTermsIsLeftOutInsteadOfDilutingTheRate()
    {
        // The share goes from 10 to 11. Nine times as much sits in a deposit nobody described.
        var alone = Build([Share()], Rising).ManagementScope!.Months;
        var mixed = Build([Share(), Deposit("LF-SEM", null)], Rising).ManagementScope!.Months;
        Assert.Equal(10m, alone[0].ReturnPct);
        Assert.Equal(alone.Select(m => m.ReturnPct), mixed.Select(m => m.ReturnPct));
        Assert.Equal(alone.Select(m => m.LinkedPct), mixed.Select(m => m.LinkedPct));
        Assert.All(mixed, m =>
        {
            Assert.Equal((1, 1), (m.Instruments, m.DeferredRdb));
            Assert.Empty(m.Blockers);
            Assert.False(m.Estimates.ContainsKey("ledger_cost"));
        });

        // Two sets of terms on one position: no single curve, so it is left out too.
        var second = Deposit("LF-B", new("prefixado", 13)) with { Id = "second", Date = "2025-02-03" };
        var conflict = Build([Share(), Deposit("LF-B", new("prefixado", 12)), second], Rising).ManagementScope!.Months;
        Assert.Equal(alone.Select(m => m.ReturnPct), conflict.Select(m => m.ReturnPct));
    }

    [Fact]
    public void WhatWasNotFixedIncomeAtCostKeepsItsTreatment()
    {
        // An RDB is deferred by name, as before.
        var rdb = Build([Share(), Deposit("RDB-1", new("pct_cdi", 100))], Rising).ManagementScope!.Months;
        Assert.All(rdb, m => Assert.Equal((1, 1), (m.Instruments, m.DeferredRdb)));
        Assert.Equal(10m, rdb[0].ReturnPct);

        // A pension plan kept in reais still enters at cost. Only fixed income changed.
        var plan = Build([Share(), Deposit("PREV-X", null, cls: "Previdência / Outros")], Rising).ManagementScope!.Months;
        Assert.All(plan, m => Assert.Equal((2, 0), (m.Instruments, m.DeferredRdb)));
        Assert.True(plan[0].Estimates.ContainsKey("ledger_cost"));
        Assert.Equal(1m, plan[0].ReturnPct);
    }
}
