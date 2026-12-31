using System.Text.Json;
using CompreiNoTopo.Api.Contracts;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// What two sources tell differently about the income of a ticker, for the owner and for the administrator.
public sealed class SourceNoticeTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly InMemorySharedMarketRepository _market = new();

    public void Dispose() => _cache.Dispose();

    private static readonly DividendDivergence[] Differences =
    [
        new("2026-08-21", "jcp", "amount", "b3", 1, 1.03, "2026-09-10", "2026-09-10"),
        new("2026-11-23", "dividend", "only_brapi", null, null, 0.5, null, "2026-12-15")
    ];

    private void Seed(string ticker, params DividendDivergence[] differences) =>
        _market.Seed(new(ticker, [], null, null, null, null) { Divergences = differences });

    private SourceNoticeReader Reader(string? primary = null) =>
        new(_market, _cache, new MarketSourcePolicy(() => primary), NullLogger<SourceNoticeReader>.Instance);

    private static PortfolioAsset Asset(string ticker, string assetClass = "Ações BR", double quantity = 1, string currency = "BRL") =>
        new(ticker, "u", ticker, ticker, assetClass, "", currency, quantity, 1, 1, 1, 1, 1, 1);

    [Fact]
    public async Task OnlyTheTickersThatDifferAreTold()
    {
        Seed("PETR4", Differences);
        Seed("VALE3");
        Assert.Equal([new SourceNotice("PETR4", "source_divergence", 2, "2026-11-23")], await Reader().ReadAsync(["PETR4", "VALE3", "ITUB4"], default));
    }

    [Fact]
    public async Task EachTickerIsReadOnceAnHourAndTheAbsentOnesToo()
    {
        Seed("PETR4", Differences);
        var reader = Reader();
        await reader.ReadAsync(["PETR4", "ITUB4"], default);
        await reader.ReadAsync(["PETR4", "ITUB4", "VALE3"], default);
        Assert.Equal([["PETR4", "ITUB4"], ["VALE3"]], _market.DivergenceReads);
    }

    [Fact]
    public async Task AFailedReadHidesTheNoticeAndIsNotKept()
    {
        Seed("PETR4", Differences);
        _market.DivergenceFailure = new InvalidOperationException();
        Assert.Empty(await Reader().ReadAsync(["PETR4"], default));
        _market.DivergenceFailure = null;
        Assert.Single(await Reader().ReadAsync(["PETR4"], default));
    }

    [Fact]
    public async Task TheOlderOrderHasNoNotice()
    {
        Seed("PETR4", Differences);
        Assert.Empty(await Reader("yahoo").ReadAsync(["PETR4"], default));
        Assert.Empty(_market.DivergenceReads);
    }

    [Fact]
    public void OnlyWhatIsHeldAndPaidInTheCountryIsAsked()
    {
        var book = new PortfolioSnapshot("u", [Asset("PETR4"), Asset("VALE3", quantity: 0), Asset("AAPL", "Stocks EUA", currency: "USD"),
            Asset("MXRF11", "FIIs"), Asset("CDB-1", "Renda Fixa"), Asset("BTC", "Cripto")], [], [], [], [], [], "");
        Assert.Equal(["MXRF11", "PETR4"], SourceNotice.Held(book));
    }

    [Fact]
    public async Task OnlyTheWholeReadCarriesTheNotice()
    {
        Seed("PETR4", Differences);
        var repo = new CompreiNoTopo.Tests.Application.PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Assets.Add(Asset("PETR4"));
        var get = new GetPortfolioUseCase(repo, notices: Reader());
        Assert.Null((await get.ExecuteAsync("u", default)).SourceNotices);
        Assert.Empty(_market.DivergenceReads);
        Assert.Equal("PETR4", Assert.Single((await get.ExecuteAsync("u", default, includeAlerts: true)).SourceNotices!).Ticker);
    }

    [Fact]
    public void TheNoticeIsInBothFormsOfTheReadAndAbsentWithoutADifference()
    {
        var book = new PortfolioSnapshot("u", [], [], [], [], [], [], "") { SourceNotices = [new("PETR4", "source_divergence", 2, "2026-11-23")] };
        foreach (var json in new[] { JsonSerializer.Serialize(book, JsonSerializerOptions.Web), JsonSerializer.Serialize(PortfolioReadResponse.From(book, null), JsonSerializerOptions.Web) })
            Assert.Contains("\"sourceNotices\":[{\"ticker\":\"PETR4\",\"reason\":\"source_divergence\",\"count\":2,\"lastExDate\":\"2026-11-23\"}]", json);
        Assert.DoesNotContain("sourceNotices", JsonSerializer.Serialize(book with { SourceNotices = null }, JsonSerializerOptions.Web));
    }

    [Fact]
    public void TheDiagnosisHasTheDifferencesAndNotInsideTheDocument()
    {
        var empty = new DividendSourceProbeResult("dump", "empty", 0, 0, 0, null, null, null, []);
        var json = JsonSerializer.SerializeToElement(new DividendSourceDiagnosisPayload("PETR4", [], empty,
            new("PETR4", [], null, null, null, null) { Divergences = Differences }), JsonSerializerOptions.Web);
        Assert.Equal((2, "amount"), (json.GetProperty("divergences").GetArrayLength(), json.GetProperty("divergences")[0].GetProperty("reason").GetString()));
        Assert.False(json.GetProperty("cache").TryGetProperty("divergences", out _));
    }
}
