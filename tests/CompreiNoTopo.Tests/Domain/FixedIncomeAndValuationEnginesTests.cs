using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class FixedIncomeAndValuationEnginesTests
{
    [Fact]
    public void FixedIncome_UsesHistoricalDailyCdiSeriesAndComputesGrossAndNetIr()
    {
        var historicalCdi = new Dictionary<DateOnly, double>
        {
            [new DateOnly(2025, 1, 2)] = 0.045513,
            [new DateOnly(2025, 1, 3)] = 0.045513,
            // 2025-01-06 is treated as a business day; 2025-01-07 omitted (holiday)
            [new DateOnly(2025, 1, 6)] = 0.045513,
            [new DateOnly(2025, 1, 8)] = 0.045513,
        };

        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-01", "Negociação", "Compra", "RDB-NU-FII", "Renda Fixa",
                10000, 1, 10000, 0, "Confirmado", "100% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI"))
        };

        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual(
            txs,
            new YieldCurveConfig("pct_cdi", 100, "CDI"),
            asOfDate: new DateOnly(2025, 1, 8),
            historicalDailyCdiPct: historicalCdi,
            ticker: "RDB-NU-FII");

        // 4 BCB business days: 10000 * (1.00045513)^4 = 10018.22
        Assert.Equal(10018.22, result.GrossBalanceBrl, precision: 2);
        Assert.Equal(18.22, result.GrossProfitBrl, precision: 2);
        Assert.Equal(22.5, result.EstimatedIrRatePct, precision: 2);
        Assert.Equal(0.98, result.EstimatedIrBrl, precision: 2);
        Assert.Equal(10003.39, result.NetBalanceBrl, precision: 2);
        Assert.Equal(3.39, result.NetProfitBrl, precision: 2);
    }

    [Fact]
    public void FixedIncome_TaxExemptLciHasZeroIr()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2025-01-02", "Negociação", "Compra", "LCI-INTER-95CDI", "Renda Fixa",
                10000, 1, 10000, 0, "Confirmado", "95% CDI", YieldCurve: new YieldCurveConfig("pct_cdi", 95, "CDI"))
        };

        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual(
            txs,
            new YieldCurveConfig("pct_cdi", 95, "CDI"),
            asOfDate: new DateOnly(2025, 7, 2),
            ticker: "LCI-INTER-95CDI");

        Assert.True(result.GrossProfitBrl > 0);
        Assert.Equal(0.0, result.EstimatedIrRatePct);
        Assert.Equal(0.0, result.EstimatedIrBrl);
        Assert.Equal(result.GrossBalanceBrl, result.NetBalanceBrl);
    }

    [Fact]
    public void Previdencia_WithCurveAndNoManualBalance_CompoundsGloballyOverMultipleAportes()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2023-01-10", "Fluxo externo", "Aporte", "PREV-IFM-B3", "Previdência / Outros",
                1, 1000, 1000, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2024-01-10", "Fluxo externo", "Aporte", "PREV-IFM-B3", "Previdência / Outros",
                1, 1000, 1000, 0, "Confirmado", "")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["PREV-IFM-B3"] = new PortfolioAsset(
                "PREV-IFM-B3", "uid-1", "PREV-IFM-B3", "Previdência B3", "Previdência / Outros",
                "Outros", "BRL", 2, 1000, 1000, 1.0, 2000, 2000,
                YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI"),
                ManualBalanceBrl: null)
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
            "uid-1",
            txs,
            existing,
            new ConsolidationMarketContext(CdiAnnualPct: 12.0, HistoricalDailyCdiPct: PricingTests.Series(12), AsOfDate: new DateOnly(2025, 1, 10)));

        var prev = Assert.Single(assets);
        Assert.Equal("fixed_income", prev.DisplayProfile!.ProfileKind);
        Assert.False(prev.DisplayProfile.HasQuantity);
        Assert.False(prev.DisplayProfile.HasAvgPrice);
        Assert.True(prev.DisplayProfile.HasGrossAndNetYield);
        Assert.Equal(2000.0, prev.InvestedBrl, precision: 2);
        Assert.True(prev.BalanceBrl > 2350.0);
        Assert.NotNull(prev.NetBalanceBrl);
        Assert.True(prev.NetBalanceBrl < prev.BalanceBrl);
    }

    [Fact]
    public void TesouroTransparenteCsv_ResolvesDiscontinuedIpca45LatestRedemptionPu()
    {
        const string sampleCsv = """
            Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha
            Tesouro IPCA+;15/05/2045;10/12/2026;6,40;6,52;0,00;1310,50;1309,90
            Tesouro IPCA+;15/05/2045;18/12/2026;6,35;6,47;0,00;1342,85;1342,10
            Tesouro Selic;01/03/2029;18/12/2026;0,10;0,11;15890,20;15885,40;15884,00
            """;

        using var reader = new StringReader(sampleCsv);
        var map = TreasuryPriceService.ParseTesouroTransparenteCsv(reader);

        Assert.Equal(1342.85, map["TESOURO-IPCA45"]);
        Assert.Equal(1342.85, map["TESOURO-IPCA2045"]);
        Assert.Equal(1342.85, map["TESOURO-IPCA-2045"]);
        Assert.Equal(15885.40, map["TESOURO-SELIC29"]);

        // Consolidating TESOURO-IPCA45 applies the resolved PU and computes gross + net yield
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-06-01", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro",
                11.87, 1263.16, 14993.71, 0, "Confirmado", "")
        };
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
            "uid-1",
            txs,
            marketContext: new ConsolidationMarketContext(TreasuryUnitPrices: map, AsOfDate: new DateOnly(2026, 12, 18)));

        var ipca45 = Assert.Single(consolidated);
        Assert.Equal("treasury", ipca45.DisplayProfile!.ProfileKind);
        Assert.Equal(1342.85, ipca45.CurrentPrice, precision: 2);
        Assert.Equal(Math.Round(11.87 * 1342.85, 2), ipca45.BalanceBrl, precision: 2);
        Assert.True(ipca45.GrossProfitBrl > 900.0);
        Assert.NotNull(ipca45.NetBalanceBrl);
    }

    [Fact]
    public void BcbSeriesParsers_ParseDailyCdiAndMonthlyIpcaJson()
    {
        const string cdiJson = """[{"data":"02/01/2025","valor":"0.045513"},{"data":"03/01/2025","valor":"0.045513"}]""";
        const string ipcaJson = """[{"data":"01/01/2025","valor":"0.16"},{"data":"01/02/2025","valor":"1.31"}]""";

        var cdi = TreasuryPriceService.ParseBcbDailySeries(cdiJson);
        var ipca = TreasuryPriceService.ParseBcbMonthlySeries(ipcaJson);

        Assert.Equal(0.045513, cdi[new DateOnly(2025, 1, 2)], precision: 6);
        Assert.Equal(0.16, ipca[(2025, 1)], precision: 2);
        Assert.Equal(1.31, ipca[(2025, 2)], precision: 2);
    }

    [Fact]
    public void StocksEua_SeparatesUsdNativeFromBrlAndEliminatesFxProfitDistortion()
    {
        // Reproduces real IRS case: 184.39 shares bought at US$ 8.31 with legacy TotalBrl stored in USD (1532.91)
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-05-10", "Negociação", "Compra", "IRS", "Stocks EUA",
                184.39, 8.3134, 1532.91, 0, "Confirmado", "", Currency: "USD")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["IRS"] = new PortfolioAsset(
                "IRS", "uid-1", "IRS", "IRSA Inversiones", "Stocks EUA", "Outros", "USD",
                184.39, 8.3134, 11.76, 5.65, 12251.61, 1532.91, DailyChangePct: 3.52)
        };

        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time,
            "uid-1",
            txs,
            existing,
            new ConsolidationMarketContext(UsdBrlRate: 5.65, MonthlyUsdBrl: new Dictionary<string, double> { { "2024-05", 5.65 } }));

        var irs = Assert.Single(consolidated);
        Assert.Equal("USD", irs.Currency);
        Assert.Equal("equities_intl", irs.DisplayProfile!.ProfileKind);
        Assert.Equal(8.3134, irs.AvgPrice, precision: 3);
        Assert.Equal(11.76, irs.CurrentPrice, precision: 2);
        Assert.Equal(3.52, irs.DailyChangePct);
        Assert.Equal(1532.91, irs.InvestedNative!.Value, precision: 2);
        Assert.Equal(Math.Round(184.39 * 11.76, 2), irs.BalanceNative!.Value, precision: 2);
        Assert.Null(irs.Pricing!.CostBrl);
        Assert.Equal("missing_cost_fx", irs.Pricing.Reason);
        Assert.Equal(Math.Round(irs.BalanceNative.Value * 5.65, 2), irs.BalanceBrl, precision: 2);

        Assert.Null(irs.ProfitabilityPct);
    }

    [Fact]
    public void DollarCostUsesTheOfficialRateOfTheTradeDate()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-05-10", "Negociação", "Compra", "XYZ", "Stocks EUA",
                10, 20, 200, 0, "Confirmado", "", Currency: "USD", ExternalId: "inv10:1"),
            // Saturday: the rate of the previous business day applies.
            new("tx2", "uid-1", "2024-06-15", "Negociação", "Compra", "XYZ", "Stocks EUA",
                10, 30, 300, 0, "Confirmado", "", Currency: "USD", ExternalId: "inv10:2")
        };
        var existing = new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase)
        {
            ["XYZ"] = new PortfolioAsset("XYZ", "uid-1", "XYZ", "XYZ", "Stocks EUA", "Outros", "USD", 20, 25, 40, 6, 4800, 0)
        };
        ConsolidationMarketContext Context(params (DateOnly Day, double Rate)[] rates) => new(UsdBrlRate: 6,
            MonthlyUsdBrl: new Dictionary<string, double> { ["2024-05"] = 5.1, ["2024-06"] = 5.4 },
            DailyPtaxSales: rates.ToDictionary(r => r.Day, r => r.Rate));

        var priced = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, existing,
            Context((new(2024, 5, 10), 5), (new(2024, 6, 14), 5.5))));
        Assert.Equal(200 * 5 + 300 * 5.5, priced.InvestedBrl, precision: 2);
        Assert.Equal(500, priced.InvestedNative!.Value, precision: 2);
        Assert.Equal((priced.InvestedBrl, null, "ptax"), (priced.Pricing!.CostBrl, priced.Pricing.Reason, priced.Pricing.CostEstimate));
        Assert.NotNull(priced.VariationPct);

        // One purchase without a rate leaves the whole cost unknown.
        var partial = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs, existing,
            Context((new(2024, 5, 10), 5))));
        Assert.Equal((null, "missing_cost_fx", null), (partial.Pricing!.CostBrl, partial.Pricing.Reason, partial.Pricing.CostEstimate));
        Assert.Null(partial.VariationPct);
    }

    [Theory]
    [InlineData(null, 13420.0)]
    [InlineData(1330.0, 13420.0)]
    [InlineData(1200.0, 0.0)]
    public void TreasuryPriceToleratesTheHistoryLag(double? observed, double balance)
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2024-06-01", "Negociação", "Compra", "TESOURO-IPCA45", "Tesouro", 10, 1100, 11000, 0, "Confirmado", "")
        };
        var months = new Dictionary<string, double> { ["2026-11"] = 1300 };
        if (observed is { } value) months["2026-12"] = value;
        var asset = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "uid-1", txs,
            marketContext: new ConsolidationMarketContext(
                TreasuryUnitPrices: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["TESOURO-IPCA45"] = 1342 },
                HistoricalMonthlyTreasuryPu: new Dictionary<string, IReadOnlyDictionary<string, double>> { ["TESOURO-IPCA45"] = months },
                AsOfDate: new DateOnly(2026, 12, 18))));
        Assert.Equal(balance, asset.BalanceBrl, precision: 2);
        Assert.Equal(balance > 0 ? null : "missing_pu", asset.Pricing!.Reason);
        // An unpriced class has no return. Minus one hundred percent would read as a total loss.
        var cls = Assert.Single(PortfolioProfitabilityEngine.BuildClassSummaries([asset]));
        Assert.Equal(balance > 0, cls.ProfitabilityPct.HasValue);
        Assert.Equal(balance > 0, cls.VariationPct.HasValue);
    }

    private static PortfolioTransaction Lot(string id, string day, double amount, string type = "Compra") =>
        new(id, "u", day, "Negocia\u00e7\u00e3o", type, "RDB-NU-X", "Renda Fixa", amount, 1, amount, 0,
            "Confirmado", "", YieldCurve: new("pct_cdi", 100), ExternalId: id);

    [Theory]
    [InlineData(1, 96, 0.9)]
    [InlineData(15, 50, 11.25)]
    [InlineData(29, 3, 21.82)]
    [InlineData(30, 0, 22.5)]
    [InlineData(180, 0, 22.5)]
    [InlineData(181, 0, 20)]
    [InlineData(361, 0, 17.5)]
    [InlineData(721, 0, 15)]
    public void FixedIncome_IofBeforeIrByCalendarAge(int days, double iof, double ir)
    {
        var day = new DateOnly(2026, 1, 1).AddDays(days);
        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual([Lot("a", "2026-01-01", 100)],
            new("pct_cdi", 100), day, bankMarks: [new("u", "RDB-NU-X", day, 200, 150, "")]);
        Assert.Equal(iof, result.Ledger!.EstimatedIofBrl);
        Assert.Equal(ir, result.EstimatedIrBrl);
        Assert.Equal(150, result.NetBalanceBrl);
        Assert.Equal(50, result.Ledger.OfficialDeductionBrl);
    }

    [Fact]
    public void FixedIncome_WithdrawalConsumesGrossOnceAndPreservesUnknownOpening()
    {
        var day = new DateOnly(2026, 6, 2);
        var rows = new[]{ Lot("a","2026-06-01",100), Lot("b","2026-06-02",100),
            Lot("sale","2026-06-02",120,"Venda"), Lot("future","2026-06-10",50) };
        var statement = new FixedIncomeStatement([new(day, 79)], [new("sale", 120, 118, 1.8, 0.2)], new("a"));
        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual(rows, new("pct_cdi", 100), day,
            cdiAnnualPct: 0, historicalDailyCdiPct: new Dictionary<DateOnly, double> { { day, 0 } },
            bankMarks: [new("u", "RDB-NU-X", day.AddDays(1), 81, 80, "", statement)]);
        Assert.Equal(80, result.GrossBalanceBrl);
        Assert.Equal(79, result.NetBalanceBrl);
        var sale = Assert.Single(result.Ledger!.Withdrawals);
        Assert.Null(sale.Allocations.First().Acquired);
        Assert.Equal(1.8, sale.Allocations.Sum(a => a.AllocatedIrBrl!.Value), 2);
        Assert.Equal(0.2, sale.Allocations.Sum(a => a.AllocatedIofBrl!.Value), 2);
        var residual = Assert.Single(result.Ledger.Lots);
        Assert.Equal(100, residual.OriginalPrincipalBrl);
        Assert.Equal(80, residual.RemainingBasisBrl);
        Assert.Null(result.Ledger.OfficialDeductionBrl);
    }

    [Fact]
    public void FixedIncome_MaturityRenewsNetAmountOnceAndRestartsTheTaxClock()
    {
        var day = new DateOnly(2026, 6, 2);
        var rows = new[] { Lot("a", "2026-06-01", 100), Lot("tax", "2026-06-02", 2, "Venda") };
        var statement = new FixedIncomeStatement([], [new("tax", 100, 98, 2, 0, true)]);
        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual(rows, new("pct_cdi", 100), day,
            historicalDailyCdiPct: new Dictionary<DateOnly, double> { { day, 0 } },
            bankMarks: [new("u", "RDB-NU-X", day.AddDays(1), 99, 98, "", statement)]);
        Assert.Equal(98, result.GrossBalanceBrl);
        Assert.Equal(98, result.NetBalanceBrl);
        var lot = Assert.Single(result.Ledger!.Lots);
        Assert.Equal(day, lot.Acquired);
        Assert.Equal(98, lot.OriginalPrincipalBrl);
        Assert.Equal(2, Assert.Single(Assert.Single(result.Ledger.Withdrawals).Allocations).AllocatedIrBrl);
    }
}
