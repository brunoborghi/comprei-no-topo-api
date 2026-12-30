using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class DailyTwrTests
{
    static readonly DateOnly End = new(2024, 2, 1);
    static readonly DividendsConsolidatedSummary Empty = new(0, 0, 0, 0, 0, [], [], []);
    static PortfolioTransaction Buy => new("1", "owner", "2024-01-30", "Negociação", "Compra", "A", "Ações BR",
        10, 10, 100, 0, "Confirmado", "", ExternalId: "inv10:1");
    static ConsolidationMarketContext Market => new(DailyBrlPrices: new Dictionary<(string, DateOnly), decimal>
    {
        [("A", End.AddDays(-2))] = 11,
        [("A", End.AddDays(-1))] = 12,
        [("A", End)] = 9
    });

    [Fact]
    public void OpenMonthUsesOverviewTotalsWithoutChangingPerformanceOrClosedMonths()
    {
        var position = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "owner", [Buy]).Single()
            with
        { BalanceBrl = 81.25, InvestedBrl = 95, Pricing = new("market", "2024-02-01", 81.25, 95, null, 0, null, []) };
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [position], End, Market);
        Assert.Equal(new[] { 120d, 81.25 }, summary.MonthlyHistory.Select(p => p.WealthBrl));
        Assert.Equal(summary.TotalInvestedBrl, summary.MonthlyHistory[^1].InvestedBrl);
        Assert.Equal(81.25m, summary.Returns!.DailyTwr!.Months[^1].ClosingBalanceBrl);
        Assert.Equal(90m, summary.Returns.DailyTwr.Months[^1].PerformanceBalanceBrl);
        Assert.Equal(-8.75m, summary.Returns.DailyTwr.ClosingAdjustmentsBrl!["A"]);
        Assert.Equal(-25m, summary.Returns.DailyTwr.Months[^1].ReturnPct);
        var closed = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [position], End.AddDays(-1), Market);
        Assert.Equal(120, closed.MonthlyHistory.Single().WealthBrl);
    }

    [Fact]
    public void ReplayUsesOriginalQuoteCutoffEvenWhenCdiHasAdvancedFurther()
    {
        var original = Market with
        {
            DailyBrlPrices = Market.DailyBrlPrices!.Where(p => p.Key.Day < End).ToDictionary(),
            HistoricalDailyCdiPct = new Dictionary<DateOnly, double> { { End, 0.05 } }
        };
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [], End, original);
        var report = summary.Returns!;
        var daily = report.DailyTwr!;
        var legacy = daily with { Months = daily.Months.Select(m => m with { ClosingBalanceBrl = null }).ToList() };
        var later = Market with { HistoricalDailyCdiPct = new Dictionary<DateOnly, double> { { End, 0.05 }, { End.AddDays(1), 0.06 } } };
        var changed = DailyTwr.Build([Buy], End, later, Empty)!;
        Assert.NotEqual(legacy.Months[^1].ReturnPct, changed.Months[^1].ReturnPct);
        var context = WealthHistoryBackfill.AtOriginalCutoff(later, legacy);
        Assert.Equal(End, context.HistoricalDailyCdiPct!.Keys.Max());
        var replay = DailyTwr.Build([Buy], End, context, Empty)!;
        var partial = summary with { MonthlyHistory = summary.MonthlyHistory.Take(1).ToList() };
        Assert.Single(WealthHistoryBackfill.RecoverPoints(partial, report, legacy, changed));
        var recovered = WealthHistoryBackfill.RecoverPoints(partial, report, legacy, replay);
        Assert.Equal(new[] { 120d, 120d }, recovered.Select(p => p.WealthBrl));
    }

    [Fact]
    public void LegacyChartPreservesObservedCloseAndStopsAtFirstMismatch()
    {
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [], End, Market);
        var report = summary.Returns!;
        var replay = report.DailyTwr!;
        var legacy = replay with { Months = replay.Months.Select(m => m with { ClosingBalanceBrl = null }).ToList() };
        var original = summary with { MonthlyHistory = [new("2024-02", "2024-02", 95, 100)] };
        var recovered = WealthHistoryBackfill.RecoverPoints(original, report, legacy, replay);
        Assert.Equal(new[] { 120d, 95d }, recovered.Select(p => p.WealthBrl));
        legacy.Months[0] = legacy.Months[0] with { ReturnPct = -25 };
        Assert.Single(WealthHistoryBackfill.RecoverPoints(original, report, legacy, replay));
    }

    [Fact]
    public void ProjectPrefersObservedBalancesAndUsesOnlyMatchingValidDailyMonths()
    {
        var end = new DateOnly(2024, 3, 1);
        var market = Market with
        {
            HistoricalMonthlyIpcaPct = new Dictionary<(int, int), double>
            { [(2024, 1)] = 1, [(2024, 2)] = -0.4, [(2024, 3)] = 2 }
        };
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [], end, market);
        var report = summary.Returns!;
        var months = report.DailyTwr!.Months;
        Assert.Null(months[0].IpcaPct);
        Assert.Equal(-0.4, months[1].IpcaPct);
        Assert.Null(months[2].IpcaPct);
        var points = report.Portfolio.Points;
        points[0] = points[0] with { Input = points[0].Input with { Balance = 123m } };
        points[1] = points[1] with { Input = points[1].Input with { Balance = null } };
        points[2] = points[2] with { Input = points[2].Input with { Balance = null, Capital = null } };
        var projected = ObservedReturns.Project(summary, report);
        Assert.Equal(new[] { 123d, 90d }, projected.MonthlyHistory.Select(p => p.WealthBrl));
        Assert.Null(points[1].Input.Balance);
        Assert.Single(ObservedReturns.Project(summary, report with { DailyTwr = null }).MonthlyHistory);
    }
    [Fact]
    public void AddsIndependentReportPreservingLegacyAndFirstDay()
    {
        var old = ObservedReturns.Build([Buy], [], End, null, Empty);
        var report = ObservedReturns.Build([Buy], [], End, Market, Empty);
        Assert.DoesNotContain("dailyTwr", JsonSerializer.Serialize(old, JsonSerializerOptions.Web));
        Assert.NotEqual(old.Revision, report.Revision);
        Assert.Equal(JsonSerializer.Serialize(old.ManagementScope), JsonSerializer.Serialize(report.ManagementScope));
        var months = report.DailyTwr!.Months;
        Assert.Equal(120m, months[0].ClosingBalanceBrl);
        Assert.Equal(90m, months[1].ClosingBalanceBrl);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [Buy], [], End, Market);
        Assert.Equal(new[] { 120d, 90d }, summary.MonthlyHistory.Select(p => p.WealthBrl));
        Assert.Equal(20m, months[0].ReturnPct!.Value, 8);
        Assert.Equal(310m, months[0].DietzPct!.Value, 8);
        Assert.Equal(-25m, months[1].ReturnPct);
        Assert.Equal(-10m, months[1].LinkedPct!.Value, 8);
        Assert.True(months[1].Provisional);
        Assert.Equal("none", report.DailyTwr.RdbSource);
        Assert.Equal("managementScope", old.PrimaryManagement!.Series);
        Assert.Equal("dailyTwr", report.PrimaryManagement!.Series);
        Assert.Equal("daily_twr", report.PrimaryManagement.Method);
        Assert.Equal("modified_dietz_monthly", report.Method);
        Assert.Equal(months[1].LinkedPct, report.PrimaryManagement.LinkedPct);
        Assert.Equal(207.5m, report.PrimaryManagement.ComparisonLinkedPct!.Value, 8);
        Assert.Equal(report.PrimaryManagement, JsonSerializer.Deserialize<ReturnReport>(
            JsonSerializer.Serialize(report, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!.PrimaryManagement);
    }

    [Fact]
    public void ComparisonDoesNotRestartAndMissingTwrCannotPromoteAnotherScope()
    {
        var sale = Buy with { Id = "2", Date = "2024-01-30", Type = "Venda", TotalBrl = 200 };
        var later = Buy with { Id = "3", Date = "2024-02-01" };
        var result = ObservedReturns.Build([Buy, sale, later], [], End, Market, Empty);
        Assert.Null(result.DailyTwr!.Months[0].DietzPct);
        Assert.NotNull(result.PrimaryManagement!.ComparisonPct);
        Assert.Null(result.PrimaryManagement.ComparisonLinkedPct);
        var invalid = ObservedReturns.Build([sale], [], End, Market, Empty);
        Assert.Equal("dailyTwr", invalid.PrimaryManagement!.Series);
        Assert.Equal("unavailable", invalid.PrimaryManagement.Quality);
        Assert.Null(invalid.PrimaryManagement.LinkedPct);
    }

    [Fact]
    public void ReferenceOnlyReplacesDailyIncomeAndLeavesOfficialScopeUnchanged()
    {
        var entry = new ConsolidatedDividendEntry("x", Buy.Date, Buy.Date, "A", "Ações BR", "Dividendos", 10, 1, "BRL", 1, 10, "x", "x");
        var book = Empty with { Entries = [entry] };
        var market = Market with { InvestorPayments = new("owner", End.AddDays(-2), End, [entry with { NetTotalBrl = 20 }]) };
        var standard = ObservedReturns.Build([Buy], [], End, Market, book);
        var report = ObservedReturns.Build([Buy], [], End, market, book);
        Assert.NotEqual(report.Revision, standard.Revision);
        Assert.Equal(JsonSerializer.Serialize(standard.ManagementScope), JsonSerializer.Serialize(report.ManagementScope));
        Assert.Equal(JsonSerializer.Serialize(standard.Portfolio), JsonSerializer.Serialize(report.Portfolio));
        Assert.Equal(130m * 12 / 11 - 100, report.DailyTwr!.Months[0].ReturnPct!.Value, 8);
        Assert.Contains("investidor10_payments", report.DailyTwr.Months[0].Estimates.Keys);
    }

    [Fact]
    public void GrossIntradayFlowsAndSinglePaymentSurviveExit()
    {
        var sale = Buy with { Id = "2", Type = "Venda", TotalBrl = 110 };
        var payment = new ConsolidatedDividendEntry("x", Buy.Date, Buy.Date, "A", "Ações BR", "Dividendos", 10, 1, "BRL", 1, 10, "x", "x");
        var report = DailyTwr.Build([Buy, sale], End, Market, Empty with { Entries = [payment, payment] })!;
        Assert.Equal(20m, report.Months[0].ReturnPct);
        Assert.Null(report.Months[1].ReturnPct);
        Assert.Null(report.Months[1].LinkedPct);
        Assert.Contains("no_exposure", report.Months[1].Blockers.Keys);
    }

    [Fact]
    public void UnquotedReceiptCarriesMarkedValueInsteadOfCostDuringConversion()
    {
        var outgoing = Buy with { Id = "2", Type = "Venda", Group = "Conversão", Date = "2024-01-31", TotalBrl = 800 };
        var incoming = outgoing with { Id = "3", Type = "Compra", Ticker = "B", Quantity = 5 };
        var direct = ObservedReturns.Build([Buy, incoming, outgoing], [], End, Market, Empty);
        var adjusted = ObservedReturns.Build([Buy, incoming with { TotalBrl = 100 }, outgoing with { TotalBrl = 100 }], [], End, Market, Empty);
        Assert.Equal(10m, direct.PrimaryManagement!.LinkedPct);
        Assert.Equal(direct.PrimaryManagement, adjusted.PrimaryManagement);
        Assert.Contains("conversion_mark", direct.DailyTwr!.Months[0].Estimates.Keys);
    }

    [Fact]
    public void SplitIsNotAnExternalFlow()
    {
        var split = Buy with { Id = "2", Type = "Desdobramento", Date = "2024-01-31", EventFactor = 2 };
        var result = DailyTwr.Build([Buy, split], End, Market, Empty)!;
        Assert.Equal(140m, result.Months[0].ReturnPct!.Value, 8);
    }

    [Fact]
    public void DoesNotChainPastUnknownBasis()
    {
        var report = DailyTwr.Build([Buy with { Type = "Venda" }], End, Market, Empty)!;
        Assert.Null(report.Months[0].ClosingBalanceBrl);
        Assert.Contains("oversold", report.Months[0].Blockers.Keys);
        Assert.All(report.Months, x => Assert.Null(x.LinkedPct));
        Assert.Contains("invalid_opening", report.Months[1].Blockers.Keys);
    }

    [Fact]
    public void CountsPublicationDaysSeparatelyAndBridgesOnlyRecentTail()
    {
        var trade = Buy with { Ticker = "RDB-X", AssetClass = "Renda Fixa", YieldCurve = new("pct_cdi", 100) };
        var market = Market with
        {
            HistoricalDailyCdiPct = new Dictionary<DateOnly, double>
            {
                [End.AddDays(-1)] = 1,
                [End.AddDays(11)] = 9
            }
        };
        var series = DailyTwr.Build([trade, trade with { Id = "2", Ticker = "RDB-Y", ExternalId = "inv10:2" }],
            End.AddDays(7), market, Empty)!;
        var month = series.Months.Last();
        Assert.Equal(End.AddDays(-1), series.LastCdiDate);
        Assert.Null(series.LastQuoteDate);
        // The current day is not published yet and is not missing.
        Assert.Equal(5, month.MissingCdiDates.Length);
        Assert.Equal(10, month.Estimates["missing_cdi"]);
        Assert.Equal(10, month.Estimates["carried_cdi"]);
        Assert.Equal(5.10100501m, month.ReturnPct!.Value, 8);
        Assert.Equal(End, DailyTwr.Build([Buy], End, Market, Empty)!.LastQuoteDate);
    }

    [Fact]
    public void SnapshotIsScopedByOwnerDateAndInstrument()
    {
        var trade = Buy with { Ticker = "RDB-X", AssetClass = "Renda Fixa", YieldCurve = new("pct_cdi", 120) };
        var market = Market with
        {
            HistoricalDailyCdiPct = new Dictionary<DateOnly, double> { { End.AddDays(-1), 1 }, { End, 1 } },
            InvestorRdbBalances = new Dictionary<(string, string, DateOnly), decimal>
            {
                [("other", "RDB-X", End.AddDays(-1))] = 500,
                [("owner", "RDB-X", End)] = 103
            }
        };
        var series = ObservedReturns.Build([trade], [], End, market, Empty).DailyTwr!;
        Assert.Equal("investidor10", series.RdbSource);
        Assert.Equal(1.2m, series.Months[0].ReturnPct);
        Assert.Equal(3m, series.Months[1].LinkedPct!.Value, 8);
        Assert.Contains("investidor10_balance", series.Months[1].Estimates.Keys);
        Assert.Null(DailyTwr.Build([trade, trade with { OwnerId = "other" }], End, market, Empty));
    }

    [Fact]
    public void RejectsDuplicateOrModifiedPrices()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const string header = "date,ticker,close\n";
            const string row = "2024-01-31,A,12.50\n";
            string Write(string data)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(data);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                File.WriteAllBytes(Path.Combine(dir.FullName, hash + ".csv"), bytes);
                return hash;
            }
            var ok = Write(header + row);
            Assert.Equal(12.5m, TestReleaseFiles.Daily(dir.FullName, ok)[("A", End.AddDays(-1))]);
            File.AppendAllText(Path.Combine(dir.FullName, ok + ".csv"), "x");
            Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Daily(dir.FullName, ok));
            Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Daily(dir.FullName, Write(header + row + row)));
        }
        finally { dir.Delete(true); }
    }
}
