using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// The class of the listed funds that are neither real estate funds nor ETFs.
public sealed class ListedFundsTests
{
    private const string Class = "Fundos Listados";
    private static readonly PortfolioTransaction Buy = new("1", "u", "2026-01-05", "Negociação", "Compra", "TEST11", Class,
        10, 100, 1000, 0, "Confirmado", "");

    [Theory]
    [InlineData("Fundos Listados")]
    [InlineData(" fundos listados ")]
    [InlineData("Fundo Listado")]
    public void TheClassIsKeptAndDoesNotBecomeAShare(string given)
    {
        Assert.Equal(Class, PortfolioConstants.NormalizeAssetClass(given));
        Assert.Equal("BRL", PortfolioConstants.NormalizeCurrency(null, given));
    }

    [Fact]
    public void ItIsShownAndPricedAsAListedAsset()
    {
        Assert.Equivalent(AssetDisplayProfileResolver.ForAssetClass("ETFs"), AssetDisplayProfileResolver.ForAssetClass(Class), strict: true);
        var asset = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [Buy]));
        Assert.Equal((Class, "last_quote"), (asset.AssetClass, asset.Pricing!.Method));
    }

    private sealed class Series : OfflineQuoteProvider
    {
        public override Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) =>
            Task.FromResult<CandleResponsePayload?>(new(symbol, symbol, "", "B3", "BRL", null, null, null, null, null, range, interval, false,
                [new(new DateTimeOffset(2026, 1, 7, 13, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), 1, 1, 1, 42, 1)], ""));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 9, 1, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task ItsDailyPricesFollowTheMarket()
    {
        var context = new ConsolidationMarketContext(DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("TEST11", new(2026, 1, 5))] = 100 });
        var result = await TwrMarketRefresh.ExtendAsync(context, [Buy], new Series(), default, new Clock());
        Assert.Equal(42, result.DailyBrlPrices![("TEST11", new(2026, 1, 7))]);
    }

    [Fact]
    public void IncomeWithoutTheEventsOfTheFundIsNotComplete()
    {
        var market = new ConsolidationMarketContext(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>>());
        Assert.False(PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary([Buy], [], new(2026, 2, 1), market).IncomeBook!.Complete);
    }

    [Fact]
    public void ATargetForItIsAcceptedAndNobodyElseReceivesTheNewKey()
    {
        var targets = UpdateClassTargetsUseCase.Normalize(new() { [Class] = 40, ["Ações BR"] = 60 })!;
        Assert.Equal((40d, 60d), (targets[Class], targets["Ações BR"]));
        Assert.DoesNotContain(Class, UpdateClassTargetsUseCase.Normalize(new() { ["FIIs"] = 40, ["Ações BR"] = 60 })!.Keys);
    }
}
