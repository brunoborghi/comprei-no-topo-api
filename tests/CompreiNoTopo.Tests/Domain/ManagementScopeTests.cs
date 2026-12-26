using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementScopeTests
{
    private static PortfolioTransaction Buy(string ticker, double amount = 100) =>
        new(ticker, "owner", "2025-01-01", "Negociação", "Compra", ticker, "Ações BR",
            10, amount / 10, amount, 0, "Confirmado", "");

    private static ReturnReport Build(PortfolioTransaction[] rows, DateOnly end,
        Dictionary<string, double> prices, ReturnReport? previous = null)
    {
        var market = new ConsolidationMarketContext(AsOfDate: end,
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>> { ["ABC3"] = prices },
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ABC3"] = [] },
            RawCloseBasis: true);
        return PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], marketContext: market, previous: previous).Returns!;
    }

    [Fact]
    public void ScopeUsesBrlFlowsExcludesRdbAndKeepsCalendarAndRevision()
    {
        var end = new DateOnly(2025, 3, 12);
        var prices = new Dictionary<string, double> { ["2025-01"] = 11, ["2025-02"] = 12, ["2025-03"] = 9 };
        PortfolioTransaction[] rows = [Buy("ABC3"), Buy("RDB-1", 9000) with { AssetClass = "Renda Fixa" }];
        var report = Build(rows, end, prices);
        var scope = report.ManagementScope!;
        Assert.Equal("portfolio_ex_rdb", scope.Scope);
        Assert.True(scope.ManagementOnly);
        Assert.All(scope.Months, m => { Assert.Equal(1, m.Instruments); Assert.Equal(1, m.DeferredRdb); });
        Assert.Equal(10m, scope.Months[0].ReturnPct);
        Assert.Equal(20m, decimal.Round(scope.Months[1].LinkedPct!.Value, 10));
        Assert.Equal(-10m, decimal.Round(scope.Months[2].LinkedPct!.Value, 10));
        Assert.False(scope.Months[1].Provisional);
        Assert.True(scope.Months[2].Provisional);
        Assert.Equal("estimated", scope.Months[2].LinkedQuality);
        Assert.Null(scope.Months[2].CommonCdiPct);
        Assert.All(report.Portfolio.Points, p => Assert.Null(p.ReturnPct));
        var restored = FirestorePortfolioRepository.UnpackReturns(FirestorePortfolioRepository.PackReturns(report));
        Assert.Equal(JsonSerializer.Serialize(scope), JsonSerializer.Serialize(restored!.ManagementScope));
        Assert.Equal(report.Revision, Build(rows, end, prices, report).Revision);
        prices["2025-01"] = 12;
        Assert.NotEqual(report.Revision, Build(rows, end, prices, report).Revision);
    }

    [Fact]
    public void RdbOnlyAndUnpairedConversionCannotProduceAPortfolioRate()
    {
        var end = new DateOnly(2025, 1, 31);
        var empty = Build([Buy("rdb-1")], end, []).ManagementScope!.Months.Single();
        Assert.Null(empty.ReturnPct);
        Assert.Contains("empty_scope", empty.Blockers.Keys);
        var report = Build([Buy("ABC3"), Buy("XYZ3") with { Group = "Conversão" }], end,
            new() { ["2025-01"] = 11 });
        var blocked = report.ManagementScope!.Months.Single();
        Assert.Null(blocked.ReturnPct);
        Assert.Null(blocked.LinkedPct);
        Assert.Contains("unsupported_book", blocked.Blockers.Keys);
        Assert.Equal(10m, ManagementComparison.Build(report).Months.Single().SubsetReturnPct);
    }
}
