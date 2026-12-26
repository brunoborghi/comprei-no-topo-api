using System.Net;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class OfficialDividendSyncTests
{
    private sealed class Responses(params string[] bodies) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            var body = bodies[Requests.Count - 1];
            return Task.FromResult(new HttpResponseMessage(body == "503" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }

    private static OfficialDividendCacheSyncService Sync(ISharedMarketRepository repo, MemoryCache cache,
        Responses b3, Responses alternate)
    {
        var source = new B3OfficialMarketDataService(new StubHttpClientFactory(b3), cache);
        var proxy = new MarketProxyService(new StubHttpClientFactory(alternate), cache, repo, source);
        return new OfficialDividendCacheSyncService(repo, source, proxy);
    }

    [Theory]
    [InlineData("ROXO34", false, false)]
    [InlineData("KLBN11", false, true)]
    [InlineData("HGRU11", true, true)]
    public async Task IdentifiedEmptyWindowPreservesHistoryAndChoice(string ticker, bool fund, bool seeded)
    {
        var repo = new InMemorySharedMarketRepository();
        if (seeded)
            repo.Seed(new CorporateEventsCacheDocument(ticker,
                [new("old", ticker, "dividend", "2024-03-21", "2024-04-10", 1, null, null, null, "BRL", "b3", "Provento")],
                "old", "b3", "reviewer", "date"));
        var before = repo.Peek(ticker);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var json = $$"""[{"code":"{{ticker[..4]}}","cashDividends":[]}]""";
        using var source = new Responses(System.Text.Json.JsonSerializer.Serialize(json));
        using var alternate = new Responses();
        Assert.True(await Sync(repo, cache, source, alternate).SyncTickerAsync(ticker, default));
        Assert.Contains(fund ? "GetListedSupplementFunds/" : "GetListedSupplementCompany/",
            Assert.Single(source.Requests).AbsolutePath);
        Assert.Same(before, repo.Peek(ticker));
        Assert.Equal(0, repo.SaveCount);
        Assert.Empty(alternate.Requests);
    }

    [Theory]
    [InlineData("503")]
    [InlineData("<html>error</html>")]
    [InlineData("[]")]
    [InlineData("""{"code":"PETR"}""")]
    [InlineData("""{"cashDividends":[]}""")]
    [InlineData("""{"code":"VALE","cashDividends":[]}""")]
    [InlineData("""{"code":"PETR","cashDividends":null}""")]
    [InlineData("""[{"code":"PETR","cashDividends":[]},null]""")]
    [InlineData("""[{"code":"PETR","cashDividends":[]},{"code":"VALE","cashDividends":[]}]""")]
    [InlineData("""{"code":"PETR","cashDividends":[{"isinCode":"BRVALEACNPR8","rate":"1,2","lastDatePrior":"21/04/2025"}]}""")]
    [InlineData("""{"code":"PETR","cashDividends":[{"typeStock":"PN","rate":"1,2","lastDatePrior":"21/04/2025"},{}]}""")]
    [InlineData("""{"code":"PETR","cashDividends":[{"rate":"x"}]}""")]
    [InlineData("""{"code":"PETR","cashDividends":[{"isinCode":"BRPETRACNOR9","rate":"1,2","lastDatePrior":"21/04/2025"}]}""")]
    [InlineData("""{"code":"VALE","cashDividends":[{"typeStock":"PN","rate":"1,2","lastDatePrior":"21/04/2025"}]}""")]
    public async Task UnverifiedWindowRemainsPendingEvenWhenCold(string body)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Responses(body);
        using var alternate = new Responses();
        var repo = new InMemorySharedMarketRepository();
        Assert.False(await Sync(repo, cache, source, alternate).SyncTickerAsync("PETR4", default));
        Assert.Equal(0, repo.SaveCount);
        Assert.Empty(alternate.Requests);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task FreshPaymentThenEmptyWindowAndFailureKeepTheSameFirestoreRevision()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-sync-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        const string payment = """
            {"code":"KLBN","cashDividends":[
              {"isinCode":"BRKLBNACNPR9","rate":"0,12","lastDatePrior":"16/12/2025","paymentDate":"09/01/2026"},
              {"isinCode":"BRKLBNCDAM18","rate":"0,61","lastDatePrior":"16/12/2025","paymentDate":"09/01/2026"}]}
            """;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Responses(payment, payment, """{"code":"KLBN","cashDividends":[]}""", "503");
        using var alternate = new Responses();
        var sync = Sync(repo, cache, source, alternate);
        Assert.True(await sync.SyncTickerAsync("KLBN11", default));
        var published = await repo.ReadDividendBaseAsync("KLBN11", default);
        Assert.NotNull(published);
        Assert.NotNull(published.Revision);
        Assert.Equal(0.61, Assert.Single(published.Events).AmountPerShare);
        Assert.True(await sync.SyncTickerAsync("KLBN11", default));
        Assert.True(await sync.SyncTickerAsync("KLBN11", default));
        Assert.False(await sync.SyncTickerAsync("KLBN11", default));
        Assert.Equal(published.Revision, (await repo.ReadDividendBaseAsync("KLBN11", default))!.Revision);
        Assert.Empty(alternate.Requests);
    }

    [Fact]
    public async Task AlphanumericIssuerUsesFreshCompanyDataAndReplayDoesNotWrite()
    {
        const string body = """
            [{"code":"B3SA","cashDividends":[
              {"isinCode":"BRB3SAACNOR6","rate":"0,10","label":"JRS CAP PROPRIO","lastDatePrior":"22/09/2026","paymentDate":"07/10/2026"}]}]
            """;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Responses(body, body, "503");
        using var alternate = new Responses();
        var repo = new InMemorySharedMarketRepository();
        var sync = Sync(repo, cache, source, alternate);
        Assert.True(await sync.SyncTickerAsync("B3SA3", default));
        Assert.True(await sync.SyncTickerAsync("B3SA3", default));
        Assert.False(await sync.SyncTickerAsync("B3SA3", default));
        Assert.Equal(3, source.Requests.Count);
        Assert.Equal("B3SA", B3OfficialMarketDataService.ExtractIssuerRadical("b3sa3"));
        Assert.Equal(1, repo.SaveCount);
        var item = Assert.Single(repo.Peek("B3SA3")!.Events);
        Assert.Equal("jcp", item.Kind);
        Assert.Equal("2026-10-07", item.PaymentDate);
        Assert.Empty(alternate.Requests);
    }
}
