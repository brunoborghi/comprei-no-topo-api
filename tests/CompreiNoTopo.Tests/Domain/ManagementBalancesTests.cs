using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementBalancesTests
{
    private static PortfolioTransaction Trade(string day, string type, double quantity, double amount) =>
        new(day, "owner", day, "Negociação", type, "ABC", "Stocks EUA", quantity, 10, amount, 0,
            "Liquidado", "", Currency: "USD", ExternalId: "inv10:" + day);

    private static ReturnInput Missing(string month, string reason = "missing_close") =>
        new(month, null, 100, 0, 0, 0, null, reason, "missing");

    [Fact]
    public void OnlyCarriesOneObservedAdjacentCloseAndNeverAcrossSplit()
    {
        var jan = Missing("2025-01") with { Balance = 120, Gap = null, Source = "close" };
        var series = ObservedReturns.Link("instrument", "ABC", [jan, Missing("2025-02"), Missing("2025-03")]);
        PortfolioTransaction[] trades = [Trade("2025-01-02", "Compra", 10, 100)];
        var resolved = ManagementBalances.Resolve(series, trades, null);
        Assert.Equal(new ManagementBalance(120, "prior_close"), resolved["2025-02"]);
        Assert.Equal(new ManagementBalance(100, "ledger_cost"), resolved["2025-03"]);
        var split = new ConsolidationMarketContext(CorporateSplitsByTicker:
            new Dictionary<string, List<HistoricalSplitEvent>> { ["ABC"] = [new(new(2025, 2, 3), 2)] });
        Assert.Equal(new ManagementBalance(100, "ledger_cost"), ManagementBalances.Resolve(series, trades, split)["2025-02"]);
        Assert.Null(series.Points[1].Input.Balance);
    }

    [Fact]
    public void AppliesNoSecondFactorToCostAndRejectsNegativeBalance()
    {
        var series = ObservedReturns.Link("instrument", "ABC", [
            Missing("2025-01", "split_basis"),
            Missing("2025-02", "split_basis") with { Balance = -1 }]);
        var values = ManagementBalances.Resolve(series, [
            Trade("2025-01-02", "Compra", 10, 100), Trade("2025-01-03", "Desdobramento", 10, 0) with { EventFactor = 2 }
        ], null);
        Assert.Equal(new ManagementBalance(100, "split_cost"), values["2025-01"]);
        Assert.Null(values["2025-02"].Balance);
    }

    [Theory]
    [InlineData(10.075, 100.75, true)]
    [InlineData(10.09, 101, false)]
    [InlineData(10.01, 100.1, false)]
    public void FractionalExitRequiresMatchingAmountAndPrecision(double bought, double soldAmount, bool accepted)
    {
        var series = ObservedReturns.Link("instrument", "ABC", [Missing("2025-01", "unsupported_book")]);
        var rows = new[] { Trade("2025-01-02", "Compra", bought, 100), Trade("2025-01-03", "Venda", 10.1, soldAmount) };
        var result = ManagementBalances.Resolve(series, rows, null)["2025-01"];
        Assert.Equal(accepted, result.Balance == 0);
        Assert.Null(ManagementBalances.Resolve(series, [rows[0], rows[1] with { ExternalId = null }], null)["2025-01"].Balance);
    }

    [Theory]
    [InlineData(9.995, 99.95, true)]
    [InlineData(9.995, 100, false)]
    [InlineData(9.8, 98, false)]
    public void WholeSaleNeedsFractionalCostEvidenceAndImmaterialResidual(double bought, double amount, bool accepted)
    {
        var inputs = new[] { "2025-01", "2025-02" }.Select(m =>
            Missing(m, "unsupported_book") with { Capital = -1 }).ToList();
        var series = ObservedReturns.Link("instrument", "ABC", inputs);
        var rows = new[] { Trade("2025-01-02", "Compra", bought, 100), Trade("2025-01-03", "Venda", 10, amount) };
        Assert.All(ManagementBalances.Resolve(series, rows, null).Values, result =>
        {
            Assert.Equal(accepted, result.Balance == 0);
            Assert.Equal(accepted, result.Estimate == "rounded_exit");
        });
    }

    [Fact]
    public void ConversionRequiresUniqueOppositeLegFromSameOwner()
    {
        var series = ObservedReturns.Link("instrument", "ABC", [
            Missing("2025-01", "conversion_basis") with { Balance = 110 }]);
        var buy = Trade("2025-01-02", "Compra", 10, 100) with { Group = "Conversão" };
        var sell = buy with { Id = "sale", Ticker = "XYZ", Type = "Venda" };
        ManagementBalance Result(params PortfolioTransaction[] trades) =>
            ManagementBalances.Resolve(series, trades, null)["2025-01"];
        Assert.Equal(new ManagementBalance(110, "paired_conversion"), Result(buy, sell));
        Assert.Null(Result(buy, sell with { OwnerId = "other" }).Balance);
        Assert.Null(Result(buy, sell with { TotalBrl = 101 }).Balance);
        Assert.Null(Result(buy, sell, sell with { Id = "other" }).Balance);
    }
}
