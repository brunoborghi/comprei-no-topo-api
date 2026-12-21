using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class PortfolioProfitabilityEngineTests
{
    [Fact]
    public void FixedIncome_MultiYearDepositsAndRedemptions_SeparatesLowVariationFromHighTwrProfitability()
    {
        // Reproduces RDB-NU-CLT pattern: opened in 2022, redeemed old lots, deposited new lot recently.
        // Remaining lot has small Variation (~3%), while cumulative TWR across 4 years is > 55%!
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2022-01-03", "Negociação", "Compra", "RDB-NU-CLT", "Renda Fixa",
                20000, 1, 20000, 0, "Confirmado", "100% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI")),
            new("tx2", "uid-1", "2025-10-01", "Negociação", "Venda", "RDB-NU-CLT", "Renda Fixa",
                30000, 1, 30000, 0, "Confirmado", "100% CDI"),
            new("tx3", "uid-1", "2025-10-02", "Negociação", "Compra", "RDB-NU-CLT", "Renda Fixa",
                45000, 1, 45000, 0, "Confirmado", "100% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI")),
        };

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(
            "uid-1",
            txs,
            marketContext: new ConsolidationMarketContext(
                CdiAnnualPct: 13.0,
                AsOfDate: new DateOnly(2026, 1, 15)));

        var rdb = Assert.Single(consolidated);
        Assert.Equal("twr_daily", rdb.ProfitabilityMethod);
        Assert.NotNull(rdb.VariationPct);
        Assert.NotNull(rdb.ProfitabilityPct);
        // Remaining lot was deposited ~3.5 months ago -> small Variation (< 8%)
        Assert.InRange(rdb.VariationPct!.Value, 1.0, 8.0);
        // Cumulative TWR over 4 years at 13% CDI -> > 60%!
        Assert.True(rdb.ProfitabilityPct!.Value > 60.0, $"Expected TWR > 60%, got {rdb.ProfitabilityPct}");
    }

    [Fact]
    public void TesouroTransparenteCsvWithHistory_BuildsMonthlyPuMapAndComputesTreasuryTwr()
    {
        const string csv = """
            Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha
            Tesouro IPCA+;15/05/2045;20/01/2025;6,80;6,90;0,00;1100,00;1099,00
            Tesouro IPCA+;15/05/2045;28/06/2025;6,50;6,60;0,00;1210,00;1209,00
            Tesouro IPCA+;15/05/2045;18/12/2026;6,35;6,47;0,00;1342,85;1342,10
            """;

        using var reader = new StringReader(csv);
        var (latest, monthlyHistory) = TreasuryPriceService.ParseTesouroTransparenteCsvWithHistory(reader);

        Assert.Equal(1342.85, latest["TESOURO-IPCA45"]);
        Assert.Equal(1100.00, monthlyHistory["TESOURO-IPCA45"]["2025-01"]);
        Assert.Equal(1210.00, monthlyHistory["TESOURO-IPCA45"]["2025-06"]);
        Assert.Equal(1342.85, monthlyHistory["TESOURO-IPCA45"]["2026-12"]);

        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-20", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro",
                5, 1100.00, 5500.00, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2025-06-28", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro",
                5, 1210.00, 6050.00, 0, "Confirmado", "")
        };

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(
            "uid-1",
            txs,
            marketContext: new ConsolidationMarketContext(
                TreasuryUnitPrices: latest,
                HistoricalMonthlyTreasuryPu: monthlyHistory,
                AsOfDate: new DateOnly(2026, 12, 18)));

        var ipca = Assert.Single(consolidated);
        Assert.Equal("twr_treasury", ipca.ProfitabilityMethod);
        // TWR = (1210/1100) * (1342.85/1210) - 1 = 1342.85/1100 - 1 = +22.08%
        Assert.Equal(22.08, ipca.ProfitabilityPct!.Value, precision: 2);
        // Simple variation on blended PM (1155) is lower (~+16.26%)
        Assert.InRange(ipca.VariationPct!.Value, 15.5, 17.0);
    }

    [Fact]
    public void ListedAsset_ModifiedDietzIncludesDividendsInProfitability()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-10", "Negociação", "Compra", "ITUB4", "Ações BR",
                100, 30.0, 3000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2025-06-15", "Renda", "Dividendo", "ITUB4", "Ações BR",
                null, null, 300.0, 0, "Confirmado", "")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["ITUB4"] = new PortfolioAsset(
                "ITUB4", "uid-1", "ITUB4", "Itaú", "Ações BR", "Bancos", "BRL",
                100, 30.0, 33.0, 1.0, 3300.0, 3000.0)
        };

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(
            "uid-1",
            txs,
            existing,
            new ConsolidationMarketContext(AsOfDate: new DateOnly(2026, 1, 10)));

        var itub = Assert.Single(consolidated);
        Assert.Equal("modified_dietz", itub.ProfitabilityMethod);
        Assert.Equal(300.0, itub.TotalDividendsBrl!.Value, precision: 2);
        // Price variation = (3300 - 3000) / 3000 = +10%
        Assert.Equal(10.0, itub.VariationPct!.Value, precision: 2);
        // Total Return with R$ 300 dividends = (3300 + 300 - 3000) / 3000 = +20%
        Assert.Equal(20.0, itub.ProfitabilityPct!.Value, precision: 2);

        // Consolidated summary exposes classSummaries and monthlyProfitability vs CDI
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(
            txs,
            consolidated,
            asOfDate: new DateOnly(2026, 1, 10),
            marketContext: new ConsolidationMarketContext(CdiAnnualPct: 12.0));

        Assert.Equal(10.0, summary.TotalVariationPct!.Value, precision: 2);
        Assert.Equal(20.0, summary.TotalProfitabilityPct!.Value, precision: 2);
        var cls = Assert.Single(summary.ClassSummaries!);
        Assert.Equal("Ações BR", cls.AssetClass);
        Assert.Equal(10.0, cls.VariationPct, precision: 2);
        Assert.Equal(20.0, cls.ProfitabilityPct, precision: 2);
        Assert.NotEmpty(summary.MonthlyProfitability!);
        Assert.Equal(20.0, summary.MonthlyProfitability![^1].PortfolioTwrPct, precision: 2);
        Assert.True(summary.MonthlyProfitability![^1].CdiTwrPct > 10.0);
    }
}
