using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementComparisonTests
{
    [Fact]
    public void UsesWeightedCapitalAndKeepsUnavailableMonthsAndOfficialTotalsIntact()
    {
        ReturnSeries Series(string key, decimal? close, decimal flow, string? estimate = null) =>
            ObservedReturns.Link("instrument", key, [
                new("2026-01", close, flow, flow, flow, 0, null, null, "close", estimate),
                new("2026-02", null, flow, 0, 0, 0, null, "missing_close", "close")]);
        var total = Series("BRL", null, 450);
        var report = new ReturnReport("v1", "R1", "2026-02-28", "modified_dietz_monthly", total, [],
            [Series("A", 110, 100), Series("CDB-1", 300, 300, "curve"), Series("C", null, 50),
                Series("rdb-2", 150, 100), Series("RDB", 50, 100)]);
        var comparison = ManagementComparison.Build(report);
        Assert.True(comparison.ManagementOnly);
        Assert.Equal("R1", comparison.Revision);
        var jan = comparison.Months[0];
        Assert.Equal(2.5m, jan.SubsetReturnPct);
        Assert.Equal(2, jan.Included);
        Assert.Equal(1, jan.Estimated);
        Assert.Equal(1, jan.ExclusionReasons["missing_close"]);
        Assert.Equal(2, jan.ExclusionReasons["rdb_deferred"]);
        Assert.Equal(5, comparison.Months[1].Excluded);
        Assert.Null(comparison.Months[1].SubsetReturnPct);
        Assert.All(total.Points, p => Assert.Null(p.ReturnPct));
        Assert.DoesNotContain(ManagementComparison.Build(report with { Portfolio = Series("BRL", 450, 450) }).Months, m => m.Month == "2026-01");
    }
}
