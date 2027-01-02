using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class PortfolioConsolidationEngineTests
{
    [Fact]
    public void SanitizeDocId_ReplacesInvalidCharsAndTruncatesTo64()
    {
        var raw = "PETR4.SA/2026:compra@" + new string('x', 80);
        var sanitized = PortfolioConsolidationEngine.SanitizeDocId(raw);

        Assert.Equal(64, sanitized.Length);
        Assert.DoesNotContain(".", sanitized);
        Assert.DoesNotContain("/", sanitized);
        Assert.DoesNotContain(":", sanitized);
        Assert.DoesNotContain("@", sanitized);
    }

    [Fact]
    public void ConsolidatePositions_ComputesWeightedAverageAndPartialSale()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 30.0, 3000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-02-10", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 40.0, 4000.0, 0, "Confirmado", ""),
            new("tx3", "uid-1", "2026-03-10", "Negociação", "Venda", "ITUB4", "Ações BR", 50, 45.0, 2250.0, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);

        var itub = Assert.Single(assets);
        Assert.Equal("ITUB4", itub.Ticker);
        Assert.Equal(150, itub.Quantity);
        Assert.Equal(35.0, itub.AvgPrice, precision: 2);
        Assert.Equal(5250.0, itub.InvestedBrl, precision: 2);
    }

    [Fact]
    public void ConsolidatePositions_RemovesAssetWhenFullySold()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "WEGE3", "Ações BR", 10, 50.0, 500.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-02-10", "Negociação", "Venda", "WEGE3", "Ações BR", 10, 55.0, 550.0, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        Assert.Empty(assets);
    }

    [Fact]
    public void DeduplicateTransactions_FiltersExactDuplicatesDeterministically()
    {
        var existing = new[]
        {
            new PortfolioTransaction("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "PETR4", "Ações BR", 10, 38.0, 380.0, 0, "Confirmado", "")
        };
        var incoming = new[]
        {
            new PortfolioTransaction("tx-dup", "uid-1", "2026-01-10", "Negociação", "Compra", "petr4", "Ações BR", 10, 38.0, 380.0, 0, "Confirmado", "dup"),
            new PortfolioTransaction("tx-new", "uid-1", "2026-01-11", "Negociação", "Compra", "PETR4", "Ações BR", 5, 39.0, 195.0, 0, "Confirmado", "new")
        };

        var (newItems, skipped) = PortfolioConsolidationEngine.DeduplicateTransactions(existing, incoming);

        Assert.Equal(1, skipped);
        var added = Assert.Single(newItems);
        Assert.Equal("tx-new", added.Id);
    }

    [Fact]
    public void DeduplicateTransactions_PreservesIdenticalSameDayOrdersWithDistinctExternalIds()
    {
        var incoming = new[]
        {
            new PortfolioTransaction("tx1", "uid-1", "2020-04-01", "Negociação", "Compra", "GOLL4", "Ações BR", 200, 10.01, 2002.0, 0, "Confirmado", "", ExternalId: "inv10:8"),
            new PortfolioTransaction("tx2", "uid-1", "2020-04-01", "Negociação", "Compra", "GOLL4", "Ações BR", 200, 10.01, 2002.0, 0, "Confirmado", "", ExternalId: "inv10:11")
        };

        var (firstNew, firstSkipped) = PortfolioConsolidationEngine.DeduplicateTransactions([], incoming);
        Assert.Equal(2, firstNew.Count);
        Assert.Equal(0, firstSkipped);

        var (reimportNew, reimportSkipped) = PortfolioConsolidationEngine.DeduplicateTransactions(firstNew, incoming);
        Assert.Empty(reimportNew);
        Assert.Equal(2, reimportSkipped);
    }

    [Fact]
    public void ConsolidatePositions_AppliesSplitReverseSplitAndBonusPreservingInvestedCost()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-01-10", "Negociação", "Compra", "BPAC11", "Ações BR", 10, 100.0, 1000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2024-03-10", "Evento corporativo", "Desdobramento", "BPAC11", "Ações BR", 20, 0, 0, 0, "Confirmado", "De 1 para 3", EventFactor: 3.0),
            new("tx3", "uid-1", "2024-06-10", "Evento corporativo", "Bonificação", "BPAC11", "Ações BR", 10, 0, 0, 0, "Confirmado", "Bônus"),
            new("tx4", "uid-1", "2024-09-10", "Evento corporativo", "Grupamento", "BPAC11", "Ações BR", 20, 0, 0, 0, "Confirmado", "De 2 para 1", EventFactor: 0.5)
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        var bpac = Assert.Single(assets);
        Assert.Equal(20, bpac.Quantity);
        Assert.Equal(1000.0, bpac.InvestedBrl, precision: 2);
        Assert.Equal(50.0, bpac.AvgPrice, precision: 2);
    }

    [Fact]
    public void ConsolidatePositions_PreservesUsdCurrencyAndNormalizesAssetClassAliases()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-10", "Negociação", "Compra", "NVDA", "Stocks EUA", 2, 130.0, 260.0, 0, "Confirmado", "", Currency: "USD"),
            new("tx2", "uid-1", "2025-01-11", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro Direto", 1, 1200.0, 1200.0, 0, "Confirmado", ""),
            new("tx3", "uid-1", "2025-01-12", "Negociação", "Compra", "PREV-IFM-B3", "Outros", 1, 1500.0, 1500.0, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        Assert.Equal(3, assets.Count);
        Assert.Equal("USD", assets.Single(a => a.Ticker == "NVDA").Currency);
        Assert.Equal("Tesouro", assets.Single(a => a.Ticker == "TESOURO-IPCA45").AssetClass);
        Assert.Equal("Previdência / Outros", assets.Single(a => a.Ticker == "PREV-IFM-B3").AssetClass);
    }

    [Fact]
    public void ConsolidatePositions_ClampsFixedIncomeRedemptionIncludingYieldToZero()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-10", "Negociação", "Compra", "RDB-NU-CLT", "Renda Fixa", 1000.0, 1.0, 1000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2025-12-10", "Negociação", "Venda", "RDB-NU-CLT", "Renda Fixa", 1125.50, 1.0, 1125.50, 0, "Confirmado", "Resgate com rendimento")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        Assert.Empty(assets);
    }

    [Fact]
    public void ConsolidatePositions_PrevidenciaNeverFreezesFirstAportePriceAndPreservesManualBalance()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2020-09-30", "Negociação", "Compra", "PREV-IFM-B3", "Outros", 1, 400.00, 400.00, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-12-15", "Negociação", "Compra", "PREV-IFM-B3", "Outros", 1, 2700.00, 2700.00, 0, "Confirmado", "")
        };

        var withoutManual = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        var prev = Assert.Single(withoutManual);
        Assert.Equal(3100.00, prev.InvestedBrl, precision: 2);
        Assert.Null(prev.Pricing!.ValueBrl);
        Assert.Equal("missing_curve", prev.Pricing.Reason);

        var existingWithManual = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["PREV-IFM-B3"] = prev with { ManualBalanceBrl = 60000.00 }
        };
        var withManual = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, existingWithManual);
        Assert.Equal(60000.00, Assert.Single(withManual).BalanceBrl, precision: 2);
    }

    [Fact]
    public void ConsolidatePositions_AppliesFixedIncomeCdiCurveAndTreasurySecondaryMarketPu()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-02", "Negociação", "Compra", "RDB-NU-TURBOUV", "Renda Fixa", 10000, 1, 10000, 0, "Confirmado", "", YieldCurve: new YieldCurveConfig("pct_cdi", 120, "CDI")),
            new("tx2", "uid-1", "2025-06-01", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro Direto", 11.87, 1100, 13057, 0, "Confirmado", "")
        };

        var ctx = new ConsolidationMarketContext(
            CdiAnnualPct: 12.0, HistoricalDailyCdiPct: PricingTests.Series(12),
            IpcaAnnualPct: 4.5,
            TreasuryUnitPrices: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["TESOURO-IPCA45"] = 1345.46
            },
            AsOfDate: new DateOnly(2026, 1, 2));

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, null, ctx);
        var rdb = assets.Single(a => a.Ticker == "RDB-NU-TURBOUV");
        Assert.True(rdb.BalanceBrl > 11300.0, $"Expected > 11300 for 120% CDI over 1y, got {rdb.BalanceBrl}");
        Assert.Equal(120, rdb.YieldCurve?.RateValue);

        var tesouro = assets.Single(a => a.Ticker == "TESOURO-IPCA45");
        Assert.Equal(1345.46, tesouro.CurrentPrice, precision: 2);
        Assert.Equal(15970.61, tesouro.BalanceBrl, precision: 2);
    }

    [Fact]
    public void BuildConsolidatedSummary_GeneratesMonthlyHistoryFromFirstTransactionIn2020()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2020-04-01", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 20, 2000, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-12-01", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 40, 4000, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, txs, assets, new DateOnly(2026, 12, 20));

        Assert.Equal("2020-04-01", summary.FirstTransactionDate);
        Assert.Empty(summary.MonthlyHistory);
        Assert.Equal(81, summary.Returns!.Portfolio.Points.Count);
        Assert.All(summary.Returns.Portfolio.Points, p => Assert.Null(p.Input.Balance));
    }
}
