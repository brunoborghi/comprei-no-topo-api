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

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
            "uid-1",
            txs,
            marketContext: new ConsolidationMarketContext(
                CdiAnnualPct: 13.0, HistoricalDailyCdiPct: PricingTests.Series(13),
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

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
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

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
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
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time,
            txs,
            consolidated,
            asOfDate: new DateOnly(2026, 1, 10),
            marketContext: new ConsolidationMarketContext(CdiAnnualPct: 12.0));

        Assert.Equal(10.0, summary.TotalVariationPct!.Value, precision: 2);
        Assert.Null(summary.TotalProfitabilityPct);
        var cls = Assert.Single(summary.ClassSummaries!);
        Assert.Equal("Ações BR", cls.AssetClass);
        Assert.Equal(10.0, cls.VariationPct!.Value, precision: 2);
        Assert.Equal(20.0, cls.ProfitabilityPct!.Value, precision: 2);
        Assert.Empty(summary.MonthlyProfitability!);
        Assert.All(summary.Returns!.Portfolio.Points, p => Assert.Null(p.Input.CdiPct));
    }

    [Fact]
    public void FiiWithCorporateDividendsAndMonthlyCloses_ComputesReinvestedTotalReturnTwr()
    {
        // Reproduces HGRU11: bought at 121, price dropped to 111 (-8.26%), paid R$ 0.90/month for 48 months
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2022-01-10", "Negociação", "Compra", "HGRU11", "FIIs",
                100, 121.0, 12100.0, 0, "Confirmado", "")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["HGRU11"] = new PortfolioAsset(
                "HGRU11", "uid-1", "HGRU11", "CSHG Renda Urbana", "FIIs", "Tijolo", "BRL",
                100, 121.0, 111.0, 1.0, 11100.0, 12100.0)
        };

        var corpDivs = new List<HistoricalDividendEvent>();
        var monthlyCloses = new Dictionary<string, double>(StringComparer.Ordinal);
        var cursor = new DateOnly(2022, 1, 1);
        for (var m = 0; m < 48; m++)
        {
            var d = cursor.AddMonths(m);
            var ym = $"{d.Year:D4}-{d.Month:D2}";
            monthlyCloses[ym] = 121.0 - (10.0 * m / 47.0);
            corpDivs.Add(new HistoricalDividendEvent(new DateOnly(d.Year, d.Month, 20), 0.90, "BRL"));
        }

        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2025, 12, 28),
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase)
            {
                ["HGRU11"] = corpDivs
            },
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase)
            {
                ["HGRU11"] = monthlyCloses
            });

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, existing, ctx);
        var hgru = Assert.Single(consolidated);

        Assert.Equal("twr_monthly", hgru.ProfitabilityMethod);
        Assert.True(hgru.VariationPct!.Value < 0);
        Assert.True(hgru.TotalDividendsBrl!.Value > 4000.0);
        Assert.True(hgru.ProfitabilityPct!.Value > 30.0, $"Expected HGRU11 TWR > 30%, got {hgru.ProfitabilityPct}");
    }

    [Fact]
    public void UsStockWithHistoricalFx_ComputesBrlTotalReturnTwr()
    {
        // Reproduces GOOG: bought at US$ 97 when USDBRL=4.20, now US$ 278.61 when USDBRL=5.65
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2022-01-10", "Negociação", "Compra", "GOOG", "Stocks EUA",
                3.0, 97.04, 291.12 * 4.20, 0, "Confirmado", "", Currency: "USD")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["GOOG"] = new PortfolioAsset(
                "GOOG", "uid-1", "GOOG", "Alphabet", "Stocks EUA", "Tech", "USD",
                3.0, 97.04, 278.61, 5.65, 4722.44, 1644.83)
        };

        var monthlyCloses = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["2022-01"] = 100.0,
            ["2023-06"] = 150.0,
            ["2025-12"] = 278.61
        };
        var monthlyFx = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["2022-01"] = 4.20,
            ["2023-06"] = 5.00,
            ["2025-12"] = 5.65
        };

        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2025, 12, 20),
            UsdBrlRate: 5.65,
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase)
            {
                ["GOOG"] = monthlyCloses
            },
            MonthlyUsdBrl: monthlyFx);

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, existing, ctx);
        var goog = Assert.Single(consolidated);

        Assert.Equal("twr_monthly", goog.ProfitabilityMethod);
        Assert.InRange(goog.VariationPct!.Value, 286.0, 287.0);
        // BRL TWR = (278.61 * 5.65) / (97.04 * 4.20) - 1 = ~+286%
        Assert.True(goog.ProfitabilityPct!.Value > 270.0, $"Expected GOOG BRL TWR > 270%, got {goog.ProfitabilityPct}");
    }

    [Fact]
    public void FixedIncomeClassTwr_IsNotDilutedByNewlyOpenedCaixinha()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2022-01-03", "Negociação", "Compra", "RDB-NU-CLT", "Renda Fixa",
                50000, 1, 50000, 0, "Confirmado", "100% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI")),
            new("tx2", "uid-1", "2025-07-01", "Negociação", "Compra", "RDB-NU-TURBOUV", "Renda Fixa",
                10000, 1, 10000, 0, "Confirmado", "120% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 120, "CDI"))
        };
        var ctx = new ConsolidationMarketContext(CdiAnnualPct: 13.0, AsOfDate: new DateOnly(2026, 1, 15));
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: ctx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, txs, consolidated, asOfDate: new DateOnly(2026, 1, 15), marketContext: ctx);

        var rfClass = Assert.Single(summary.ClassSummaries!);
        Assert.Equal("Renda Fixa", rfClass.AssetClass);
        Assert.True(rfClass.ProfitabilityPct > 60.0, $"Expected Renda Fixa class TWR > 60%, got {rfClass.ProfitabilityPct}");
    }

    [Fact]
    public void NominalCotahistSplit_DoesNotCreateFalseMinus50Drop()
    {
        // BBAS3 2:1 split in 2024-04: nominal COTAHIST drops from 56.00 to 28.00
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-03-01", "Negociação", "Compra", "BBAS3", "Ações BR", 100, 56.0, 5600.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2024-04-16", "Evento corporativo", "Desdobramento", "BBAS3", "Ações BR", 100, 0, 0, 0, "Confirmado", "", EventFactor: 2.0)
        };
        var closes = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["2024-03"] = 56.0,
            ["2024-04"] = 28.0,
            ["2024-05"] = 28.0
        };
        var splits = new List<HistoricalSplitEvent> { new(new DateOnly(2024, 4, 16), 2.0) };

        var metrics = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
            txs,
            currentBalanceBrl: 5600.0,
            currentInvestedBrl: 5600.0,
            fxRate: 1.0,
            isUsd: false,
            asOfDate: new DateOnly(2024, 5, 30),
            currentPriceNative: 28.0,
            monthlyClosesNative: closes,
            corporateSplits: splits);

        Assert.Equal("twr_monthly", metrics.ProfitabilityMethod);
        Assert.InRange(metrics.ProfitabilityPct, -1.0, 1.0);
    }

    // The dividend is the amount paid on the day. Closes restated by a later split are in another unit.
    [Theory]
    [InlineData(10.0, 10.0)]
    [InlineData(20.0, 10.0)]
    public void PaidDividendYieldsTheSameOnTradedAndRestatedCloses(double before, double after)
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-01-10", "Negociação", "Compra", "ABCD3", "Ações BR", 50, 0, 1000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2024-04-16", "Evento corporativo", "Desdobramento", "ABCD3", "Ações BR", 50, 0, 0, 0, "Confirmado", "", EventFactor: 2.0)
        };
        var closes = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["2024-01"] = before,
            ["2024-02"] = before,
            ["2024-03"] = before,
            ["2024-04"] = after,
            ["2024-05"] = after
        };

        var metrics = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
            txs,
            currentBalanceBrl: 1000.0,
            currentInvestedBrl: 1000.0,
            fxRate: 1.0,
            isUsd: false,
            asOfDate: new DateOnly(2024, 5, 30),
            currentPriceNative: after,
            corporateDividends: [new HistoricalDividendEvent(new DateOnly(2024, 2, 15), 2.0, "BRL")],
            monthlyClosesNative: closes,
            corporateSplits: [new HistoricalSplitEvent(new DateOnly(2024, 4, 16), 2.0)]);

        // R$ 2.00 on a share traded at R$ 20.00: ten percent, whichever unit the closes are in.
        Assert.InRange(metrics.ProfitabilityPct, 9.9, 10.1);
        Assert.Equal(100.0, metrics.TotalDividendsBrl, 2);
    }

    [Fact]
    public void ListedClassTwr_PreservesHistoricalCompoundingAcrossNewInflowsAndClosedPositions()
    {
        // 2022-01: buy OLD1 for R$ 1,000 -> doubles to R$ 2,000 in 2022-02 -> sold in 2022-03
        // 2022-03: buy NEW1 for R$ 10,000 -> stays flat at R$ 10,000 in 2022-04
        // Weighted average of active assets would be 0%; true class TWR is +100%!
        var txs = new List<PortfolioTransaction>
        {
            new("t1", "uid-1", "2022-01-05", "Negociação", "Compra", "OLD1", "Ações BR", 100, 10.0, 1000.0, 0, "Confirmado", ""),
            new("t2", "uid-1", "2022-03-01", "Negociação", "Venda", "OLD1", "Ações BR", 100, 20.0, 2000.0, 0, "Confirmado", ""),
            new("t3", "uid-1", "2022-03-02", "Negociação", "Compra", "NEW1", "Ações BR", 1000, 10.0, 10000.0, 0, "Confirmado", "")
        };
        var closes = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase)
        {
            ["OLD1"] = new Dictionary<string, double> { ["2022-01"] = 10.0, ["2022-02"] = 20.0, ["2022-03"] = 20.0 },
            ["NEW1"] = new Dictionary<string, double> { ["2022-03"] = 10.0, ["2022-04"] = 10.0 }
        };
        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2022, 4, 30),
            MonthlyClosesByTicker: closes);

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: ctx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, txs, consolidated, asOfDate: new DateOnly(2022, 4, 30), marketContext: ctx);

        var acoesClass = Assert.Single(summary.ClassSummaries!);
        Assert.True(acoesClass.ProfitabilityPct > 80.0, $"Expected class TWR ~100% (preserving closed OLD1 gain), got {acoesClass.ProfitabilityPct}");
    }

    [Fact]
    public void BuildDividendsConsolidatedSummary_AppliesJcpTaxAndPtaxConversion()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("t1", "uid-1", "2024-01-02", "Negociação", "Compra", "PETR4", "Ações BR", 100, 35.0, 3500.0, 0, "Confirmado", ""),
            new("t2", "uid-1", "2024-01-02", "Negociação", "Compra", "AAPL", "Stocks EUA", 10, 180.0, 1800.0, 0, "Confirmado", "", Currency: "USD")
        };
        var divs = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase)
        {
            ["PETR4"] = [new(new DateOnly(2025, 6, 15), 1.0, "BRL", IsJcp: true, PaymentDate: new DateOnly(2025, 6, 30), Source: "b3", Label: "JCP")],
            ["AAPL"] = [new(new DateOnly(2025, 6, 10), 0.25, "USD", IsJcp: false, PaymentDate: new DateOnly(2025, 6, 15), Source: "yahoo", Label: "Dividend")]
        };
        var fx = new Dictionary<string, double>(StringComparer.Ordinal) { ["2025-06"] = 5.50 };
        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2025, 7, 1),
            UsdBrlRate: 5.50,
            CorporateDividendsByTicker: divs,
            MonthlyUsdBrl: fx);

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: ctx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, txs, consolidated, asOfDate: new DateOnly(2025, 7, 1), marketContext: ctx);

        Assert.NotNull(summary.DividendsSummary);
        // PETR4 (2025 JCP 15% IR): 100 * 1.0 * 0.85 = 85.00 BRL
        // AAPL (US 30% withholding): 10 * 0.25 * 0.70 * 5.50 = 9.625 -> 9.62 BRL => Total 94.62 BRL
        Assert.Equal(94.62, summary.DividendsSummary!.TotalAllTimeBrl, precision: 2);
        Assert.Equal(94.62, summary.DividendsSummary.Total12mBrl, precision: 2);
        Assert.Equal(2, summary.DividendsSummary.Entries.Count);
    }

    [Fact]
    public void Visc11_DuplicateCompetenceEvents_CountOnceInLedgerAndTwr()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("t1", "uid-1", "2026-01-05", "Negociação", "Compra", "VISC11", "FIIs", 360, 100.0, 36000.0, 0, "Confirmado", "")
        };
        var duplicateDivs = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2026, 5, 29), 0.84, "BRL", PaymentDate: new DateOnly(2026, 6, 15), Source: "b3", Label: "Rendimento"),
            new(new DateOnly(2026, 6, 30), 0.84, "BRL", PaymentDate: new DateOnly(2026, 6, 15), Source: "cvm", Label: "Rendimento FII (CVM)")
        };
        var closes = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase)
        {
            ["VISC11"] = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["2026-01"] = 100.0,
                ["2026-02"] = 100.0,
                ["2026-03"] = 100.0,
                ["2026-04"] = 100.0,
                ["2026-05"] = 100.0,
                ["2026-06"] = 100.0
            }
        };
        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2026, 6, 30),
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase)
            {
                ["VISC11"] = duplicateDivs
            },
            MonthlyClosesByTicker: closes);

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: ctx);
        var visc = Assert.Single(consolidated);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time,
            txs, consolidated, asOfDate: new DateOnly(2026, 6, 30), marketContext: ctx);

        Assert.Equal(302.40, visc.TotalDividendsBrl!.Value, precision: 2);
        Assert.NotNull(summary.DividendsSummary);
        var paid = summary.DividendsSummary!.Entries.Where(e => e.Ticker == "VISC11" && e.Status == "Pago").ToList();
        Assert.Single(paid);
        Assert.Equal(302.40, paid[0].NetTotalBrl, precision: 2);

        var singleCtx = ctx with
        {
            CorporateDividendsByTicker = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase)
            {
                ["VISC11"] = [duplicateDivs[0]]
            }
        };
        var singleConsolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: singleCtx);
        var singleSummary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time,
            txs, singleConsolidated, asOfDate: new DateOnly(2026, 6, 30), marketContext: singleCtx);
        Assert.Equal(singleConsolidated[0].ProfitabilityPct, visc.ProfitabilityPct);
        Assert.Equal(
            singleSummary.ClassSummaries!.Single(c => c.AssetClass == "FIIs").ProfitabilityPct,
            summary.ClassSummaries!.Single(c => c.AssetClass == "FIIs").ProfitabilityPct);
    }

    [Fact]
    public void Petr4_FuturePayment_IsUpcomingAndExcludedFromReceivedTotals()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("t1", "uid-1", "2026-01-05", "Negociação", "Compra", "PETR4", "Ações BR", 1000, 30.0, 30000.0, 0, "Confirmado", "")
        };
        var divs = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase)
        {
            ["PETR4"] =
            [
                new(new DateOnly(2026, 12, 7), 1.21, "BRL", PaymentDate: new DateOnly(2026, 12, 23), Source: "b3", Label: "Dividendo")
            ]
        };
        var ctx = new ConsolidationMarketContext(
            AsOfDate: new DateOnly(2026, 12, 21),
            CorporateDividendsByTicker: divs);

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, marketContext: ctx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time,
            txs, consolidated, asOfDate: new DateOnly(2026, 12, 21), marketContext: ctx);

        var entry = Assert.Single(summary.DividendsSummary!.Entries);
        Assert.Equal("A Receber", entry.Status);
        Assert.Equal(1210.00, summary.DividendsSummary.UpcomingTotalBrl, precision: 2);
        Assert.Equal(0.0, summary.DividendsSummary.TotalAllTimeBrl, precision: 2);
        Assert.Equal(0.0, summary.DividendsSummary.Total12mBrl, precision: 2);
    }
}
