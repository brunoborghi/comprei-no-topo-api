using CompreiNoTopo.Tests.Settings;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class PortfolioFundamentalsTests
{
    static Dictionary<string, object> Asset(string ticker, string category = "Ações BR", double quantity = 1) =>
        new() { ["ownerId"] = "owner", ["ticker"] = ticker, ["assetClass"] = category, ["quantity"] = quantity };

    [Fact]
    public void OnlyCurrentOwnedBrazilianPositions()
    {
        Assert.Equal(("PETR4", "Ações BR"), PortfolioFundamentalsWorker.Position("owner", Asset(" petr4.sa ")));
        Assert.Null(PortfolioFundamentalsWorker.Position("other", Asset("PETR4")));
        Assert.Null(PortfolioFundamentalsWorker.Position("owner", Asset("PETR4", quantity: 0)));
        Assert.Null(PortfolioFundamentalsWorker.Position("owner", Asset("BOVA11", "ETFs")));
        Assert.Null(PortfolioFundamentalsWorker.Position("owner", Asset("bad/path")));
    }

    private sealed class Pages : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public int Tables;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "www.tesourotransparente.gov.br")
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent(
                    "Tipo;Vencimento;Base;Compra;Venda;PUCompra;PUVenda;PUBase\n" +
                    "Tesouro IPCA+;15/05/2045;04/05/2026;0;0;0;1234,56;0")
                });
            if (request.RequestUri!.Host == "api.mercadobitcoin.net")
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent(
                    """[{"pair":"BTC-BRL","last":"123456.78"}]""")
                });
            if (request.RequestUri.Host == "data.sec.gov")
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent(
                    request.RequestUri.AbsolutePath.Contains("submissions")
                    ? """{"cik":"0001652044","name":"Alphabet","tickers":["GOOG"],"filings":{"recent":{"form":[]}}}"""
                    : """{"cik":1652044,"facts":{}}""")
                });
            if (request.RequestUri.Host == "brapi.dev")
            {
                // As the source answers now: a position scraped and nothing else is not up to date.
                var funds = request.RequestUri.AbsolutePath.Contains("funds");
                var rows = Enumerable.Range(10, 60).Select(i => $"TEST{i}").Append(funds ? "HGLG11" : "PETR4").Select(t =>
                    $$$"""{"symbol":"{{{t}}}","metrics":{"{{{(funds ? "priceToNav" : "priceToBook")}}}":1.2}}""");
                var body = request.RequestUri.AbsolutePath.Contains("screener")
                    ? $$$"""{"results":[{{{string.Join(',', rows)}}}],"pagination":{"page":1,"limit":200,"totalItems":61,"totalPages":1,"hasNextPage":false}}"""
                    : """{"results":[],"fiis":[]}""";
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
            }
            if (request.RequestUri.Host.Contains("fundamentus"))
            {
                Interlocked.Increment(ref Tables);
                var fii = request.RequestUri.AbsolutePath.Contains("fii");
                var names = fii ? "Dividend Yield|FFO Yield|Vacância Média" : "P/L|ROE|Div.Yield|EV/EBITDA|ROIC";
                var header = "<tr><th>Papel</th><th>Cotação</th><th>P/VP</th>" +
                    string.Concat(names.Split('|').Select(n => $"<th>{n}</th>")) + "</tr>";
                var rows = string.Concat(Enumerable.Range(10, 55).Select(i =>
                    $"<tr><td>TEST{i}</td><td>12</td><td>1,5</td>" +
                    string.Concat(names.Split('|').Select(_ => "<td>7%</td>")) + "</tr>"));
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(header + rows) });
            }
            if (request.RequestUri.Host != "investidor10.com.br" && request.RequestUri.Host != "statusinvest.com.br")
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            Interlocked.Increment(ref Calls);
            var symbol = request.RequestUri.AbsolutePath.TrimEnd('/').Split('/').Last().ToUpperInvariant();
            var heading = request.RequestUri.Host.Contains("investidor10")
                ? $"<h1>{symbol}</h1><h2>Empresa</h2>" : $"<h1>{symbol} - Empresa</h1>";
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(heading + " P/VP 1,21") });
        }
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task ColdTreasuryJobNeverPublishesTheInteractiveSnapshot()
    {
        Assert.Equal("127.0.0.1:18631", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-treasury-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var factory = new FirestoreDbFactory(db);
        var shared = new FirestoreSharedMarketRepository(factory);
        var indicator = db.Document("officialIndicators/bond-TESOURO-IPCA45");
        using var pages = new Pages();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var treasury = new TreasuryPriceService(pages, cache, new DadosDeMercadoService(pages, cache), shared);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var official = new OfficialMarketCollector(factory, new BrazilDisclosures(pages, cache),
            new EdgarDisclosures(pages, config, cache), new B3OfficialMarketDataService(pages, cache), treasury,
            new MarketProxyService(pages, cache), pages, cache, config, LiveSettings.Defaults, NullLogger<OfficialMarketCollector>.Instance, PortfolioReleases.Empty);
        var jobs = new JobReservations(factory, config);
        Task<JobLease> Reserve() => jobs.ReserveAsync("bond", "v1", TimeSpan.FromSeconds(40), ct);
        Task<OfficialIndicators?> Sync(JobLease lease) => official.Sync(null, "TESOURO-IPCA45", "Tesouro",
            null, lease.Step("indicators"), ct);

        config["Jobs:Role"] = "rehearsal";
        var rehearsal = await Reserve();
        Assert.Equal(1234.56, (await Sync(rehearsal))!.Metrics["redemptionPrice"].Value);
        Assert.Null(await shared.GetSnapshotAsync("treasury", ct));
        Assert.False((await indicator.GetSnapshotAsync(ct)).Exists);

        config["Jobs:Role"] = "compatibility";
        var expired = await Reserve();
        await db.Collection("jobSlots").Document(expired.Slot).UpdateAsync("until", DateTime.UnixEpoch, cancellationToken: ct);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Sync(expired));
        Assert.Null(await shared.GetSnapshotAsync("treasury", ct));
        Assert.False((await indicator.GetSnapshotAsync(ct)).Exists);

        var live = await Reserve();
        Assert.Equal(1234.56, (await Sync(live))!.Metrics["redemptionPrice"].Value);
        Assert.True((await indicator.GetSnapshotAsync(ct)).Exists);
        Assert.Null(await shared.GetSnapshotAsync("treasury", ct));
        Assert.Equal(1234.56, (await treasury.GetSecondaryMarketUnitPricesAsync(ct))["TESOURO-IPCA45"]);
        Assert.NotNull(await shared.GetSnapshotAsync("treasury", ct));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task InitialAndNewPositionsAreSavedWithoutProfileRequests()
    {
        Assert.Equal("127.0.0.1:18631", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-fund-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var factory = new FirestoreDbFactory(db);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Market:OfficialOwners"] = "owner" }).Build();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var pages = new Pages();
        var tables = new FundamentalsWorker(factory, pages, config, LiveSettings.Defaults, NullLogger<FundamentalsWorker>.Instance,
            new BrapiClient(pages, new(cache), () => "test-key"));
        var market = new MarketEnrichment(tables, factory, pages, cache, config, LiveSettings.Defaults, NullLogger<MarketEnrichment>.Instance);
        var official = new OfficialMarketCollector(factory, new BrazilDisclosures(pages, cache),
            new EdgarDisclosures(pages, config, cache), new B3OfficialMarketDataService(pages, cache),
            new TreasuryPriceService(pages, cache, new DadosDeMercadoService(pages, cache)),
            new MarketProxyService(pages, cache), pages, cache,
            config, LiveSettings.Defaults, NullLogger<OfficialMarketCollector>.Instance, PortfolioReleases.Empty);
        var jobs = new JobReservations(factory, config);
        var reader = new FirestorePortfolioRepository(db);
        var worker = new PortfolioFundamentalsWorker(reader, market, config, LiveSettings.Defaults, NullLogger<PortfolioFundamentalsWorker>.Instance, official, jobs);
        var assets = db.Collection("users").Document("owner").Collection("assets");
        await assets.Document("stock").SetAsync(Asset("PETR4"), cancellationToken: ct);
        async Task Check(string key)
        {
            var doc = db.Collection("marketFundamentals").Document(key);
            Assert.True((await doc.GetSnapshotAsync(ct)).Exists);
            Assert.Contains("investidor10", (await doc.GetSnapshotAsync(ct)).GetValue<string>("json"));
        }
        Assert.Null(await market.Find("PETR4", "Ações BR", ct));
        Assert.Equal(0, pages.Calls);
        Assert.Equal(0, pages.Tables);
        Assert.True(await tables.Collect(jobs, ct));
        Assert.True(await tables.Collect(jobs, ct));
        Assert.Equal(2, pages.Tables);
        Assert.Equal(1.5, (await tables.Find("TEST12", "FIIs", ct))!.Value.Data.Pvp);
        Assert.Equal(55, (await db.Document("marketFundamentals/resultado").GetSnapshotAsync(ct)).GetValue<int>("count"));
        Assert.Equal((1, 0), await worker.Sweep(ct));
        await Check("stock-PETR4");
        await assets.Document("duplicate").SetAsync(Asset("PETR4"), cancellationToken: ct);
        await assets.Document("fund").SetAsync(Asset("HGLG11", "FIIs"), cancellationToken: ct);
        Assert.Equal((2, 0), await worker.Sweep(ct));
        await Check("fii-HGLG11");
        await assets.Document("stock").DeleteAsync(cancellationToken: ct);
        await assets.Document("duplicate").DeleteAsync(cancellationToken: ct);
        Assert.Equal((1, 0), await worker.Sweep(ct));
        Assert.Equal(4, pages.Calls);
        await assets.Document("crypto").SetAsync(Asset("BTC", "Cripto"), cancellationToken: ct);
        await assets.Document("us").SetAsync(Asset("GOOG", "Stocks EUA"), cancellationToken: ct);
        var shared = db.Collection("officialIndicators");
        Assert.Equal((3, 0), await worker.Sweep(ct));
        Assert.Equal(123456.78, (await official.Read("BTC", "Cripto", ct))!.Metrics["price"].Value);
        Assert.Equal("0001652044", (await official.Read("GOOG", "Stocks EUA", ct))!.IssuerId);
        Assert.Null(await official.Read("RDB-PRIVATE", "Renda Fixa", ct));
        Assert.DoesNotContain("owner", (await shared.Document("crypto-BTC").GetSnapshotAsync(ct)).GetValue<string>("json"));
    }
}
