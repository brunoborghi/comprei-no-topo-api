using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class PricingTests
{
    internal static Dictionary<DateOnly, double> Series(double annual) => Enumerable.Range(0, 2200)
        .Select(i => new DateOnly(2021, 1, 1).AddDays(i)).Where(FixedIncomeYieldEngine.IsBusinessDay)
        .ToDictionary(day => day, _ => (Math.Pow(1 + annual / 100, 1d / 252) - 1) * 100);

    static PortfolioTransaction Buy(string ticker, string cls = "Renda Fixa", double total = 1000) =>
        new(ticker, "u", "2025-04-29", "Negociação", "Compra", ticker, cls, 10, total / 10, total, 0, "Confirmado", "",
            YieldCurve: cls is "Renda Fixa" or "Previdência / Outros" ? new("pct_cdi", 100) : null);

    static readonly ConsolidationMarketContext Market = new(AsOfDate: new(2025, 5, 2),
        HistoricalDailyCdiPct: new Dictionary<DateOnly, double> { { new(2025, 4, 30), 0.1 }, { new(2025, 5, 2), 0.1 } });
    static PortfolioAsset Price(PortfolioTransaction tx, PortfolioAsset? old = null, ConsolidationMarketContext? ctx = null) =>
        Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [tx], old == null ? null :
            new Dictionary<string, PortfolioAsset> { { tx.Ticker!, old } }, ctx ?? Market));

    [Fact]
    public void EstimatedCurveTailPreservesValueButDoesNotFillInternalGaps()
    {
        var tx = Buy("RDB1");
        var rates = new Dictionary<DateOnly, double> { [new(2025, 4, 30)] = 0.1 };
        var market = Market with { HistoricalDailyCdiPct = rates };
        var estimated = Price(tx, ctx: market);
        Assert.Equal("2025-04-30", estimated.Pricing!.EstimatedAfter);
        Assert.True(estimated.Pricing.ValueBrl >= 1001);
        Assert.Null(Price(tx, ctx: market with { AsOfDate = new(2025, 5, 9) }).Pricing!.ValueBrl);
        rates[new(2025, 5, 5)] = 0.1;
        Assert.Null(Price(tx, ctx: market with { AsOfDate = new(2025, 5, 5) }).Pricing!.ValueBrl);
    }

    [Fact]
    public void ContractCalendarFlowsAndGap()
    {
        var tx = Buy("CDB1");
        Assert.Equal(1002.00, Price(tx).BalanceBrl, 2);
        Assert.False(FixedIncomeYieldEngine.IsBusinessDay(new(2025, 5, 1)));
        Assert.Equal("missing_rate", Price(tx, ctx: Market with { HistoricalDailyCdiPct = null }).Pricing!.Reason);
        var pension = Buy("PREV", "Previdência / Outros");
        var second = pension with { Id = "2", Date = "2025-04-30", TotalBrl = 500, Quantity = 5 };
        var result = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [pension, second], marketContext: Market);
        Assert.Equal(1502.50, Assert.Single(result).BalanceBrl, 2);
        var fixedTx = tx with { YieldCurve = new("prefixado", 0) };
        var sale = fixedTx with { Id = "3", Date = "2025-04-30", Type = "Venda", TotalBrl = 200, Quantity = 2 };
        Assert.Equal(800, Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [fixedTx, sale], marketContext: Market)).BalanceBrl, 2);
    }

    [Fact]
    public void MissingPriceCostAndHistoricalConversion()
    {
        var bond = Price(Buy("TESOURO-IPCA45", "Tesouro"));
        Assert.Null(bond.Pricing!.ValueBrl);
        Assert.Null(bond.ProfitabilityPct);
        var usd = Buy("XYZ", "Stocks EUA", 100) with { Currency = "USD" };
        var existing = Price(usd) with { CurrentPrice = 12, FxRate = 6 };
        var missing = Price(usd, existing);
        Assert.Null(missing.Pricing!.CostBrl);
        Assert.Null(missing.VariationPct);
        var monthOnly = Price(usd, existing, Market with { MonthlyUsdBrl = new Dictionary<string, double> { { "2025-04", 5 } } });
        Assert.Null(monthOnly.Pricing!.CostBrl);
        var converted = Price(usd with { TotalBrl = 500 }, existing);
        Assert.Equal(220, converted.BalanceBrl - converted.InvestedBrl, 2);
        var bdr = Buy("ABCD34", "BDRs", 200) with { FeesBrl = 2 };
        Assert.Null(Price(bdr).Pricing!.ValueBrl);
        var priced = Price(bdr, Price(bdr) with { CurrentPrice = 22 });
        Assert.Equal(18, priced.BalanceBrl - priced.InvestedBrl, 2);
    }

    [Fact]
    public void DuplicateCodeMaturityAndInvalidQuotes()
    {
        var first = Buy("RDB") with { CustomProductId = "A" };
        var other = first with { Id = "second", CustomProductId = "B" };
        var result = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [first, other], marketContext: Market);
        Assert.Equal("contract_conflict", Assert.Single(result).Pricing!.Reason);
        var original = Price(first);
        var expired = Price(first, original with { Pricing = original.Pricing! with { Maturity = "2025-05-02" } });
        Assert.Equal("matured", expired.Pricing!.Reason);
        var csv = "Tipo;Vencimento;Base;Compra;Venda;PU Compra;PU Venda;PU Base\nTesouro IPCA+;15/05/2045;02/05/2025;0;0;1500;0;1400";
        Assert.Empty(CompreiNoTopo.Infrastructure.Market.TreasuryPriceService.ParseTesouroTransparenteCsv(new StringReader(csv)));
        if (Environment.GetEnvironmentVariable("PRICING_EXAMPLE") is { } path)
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[] { original, expired },
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    [Fact]
    public async Task ShadowManualZeroAndRestoreIsolatedContract()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var first = Buy("CDB-A") with { YieldCurve = new("prefixado", 10), CustomProductId = "one" };
        var other = Buy("CDB-B") with { YieldCurve = new("prefixado", 12), CustomProductId = "two" };
        repo.Transactions.AddRange([first, other]);
        var b = Price(other) with { Name = "Banco" };
        repo.Assets.AddRange([Price(first) with { ManualBalanceBrl = 500, Name = "Banco", BalanceBrl = 500 }, b]);
        var update = new UpdateAssetValuationUseCase(repo, repo, repo);
        var preview = await update.ExecuteAsync("u", "CDB-A", new(0), default, true, maturity: "2030-01-01");
        Assert.Equal(0, preview.Asset!.Pricing!.ValueBrl);
        Assert.Equal(500, repo.Assets[0].BalanceBrl);
        var saved = await update.ExecuteAsync("u", "CDB-A", new(0), default, maturity: "2030-01-01");
        Assert.Equal("manual", saved.Asset!.Pricing!.Method);
        Assert.Equal("curve", b.Pricing!.Method);
        Assert.Equal(b, repo.Assets.Single(x => x.Ticker == "CDB-B"));
        var restored = await update.ExecuteAsync("u", "CDB-A", new(), default, restore: 0, expected: 1);
        Assert.Equal(500, restored.Asset!.BalanceBrl);
        Assert.Equal(2, restored.Asset.Pricing!.History.Count);
        Assert.Equal(2, repo.Transactions.Count);
        var rejected = await update.ExecuteAsync("u", "CDB-A", new(-10), default);
        Assert.False(rejected.Ok);
        await Assert.ThrowsAsync<CompreiNoTopo.Application.Abstractions.PortfolioConflictException>(() =>
            update.ExecuteAsync("u", "CDB-A", new(800), default, expected: 1));
        Assert.Equal(500, repo.Assets.Single(x => x.Ticker == "CDB-A").BalanceBrl);
    }
}
