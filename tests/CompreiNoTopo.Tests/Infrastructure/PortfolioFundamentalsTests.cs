using CompreiNoTopo.Api.Extensions;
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
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host.Contains("fundamentus"))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            Interlocked.Increment(ref Calls);
            var symbol = request.RequestUri.AbsolutePath.TrimEnd('/').Split('/').Last().ToUpperInvariant();
            var heading = request.RequestUri.Host.Contains("investidor10")
                ? $"<h1>{symbol}</h1><h2>Empresa</h2>" : $"<h1>{symbol} - Empresa</h1>";
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(heading + " P/VP 1,21") });
        }
    }

    [Fact]
    public async Task InitialAndNewPositionsAreSavedWithoutProfileRequests()
    {
        if (Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST") != "127.0.0.1:18631") return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var db = new FirestoreDbBuilder { ProjectId = "demo-fund-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var factory = new FirestoreDbFactory(db);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["Market:OfficialOwners"] = "owner" }).Build();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var pages = new Pages();
        using var tables = new FundamentalsWorker(factory,pages,config,NullLogger<FundamentalsWorker>.Instance);
        var market = new MarketEnrichment(tables,factory,pages,cache,config,NullLogger<MarketEnrichment>.Instance);
        using var worker = new PortfolioFundamentalsWorker(factory,market,config,NullLogger<PortfolioFundamentalsWorker>.Instance);
        var assets = db.Collection("users").Document("owner").Collection("assets");
        await assets.Document("stock").SetAsync(Asset("PETR4"), cancellationToken: ct);
        async Task Check(string key)
        {
            var doc = db.Collection("marketFundamentals").Document(key);
            while (!(await doc.GetSnapshotAsync(ct)).Exists) await Task.Delay(100,ct);
            Assert.Contains("investidor10",(await doc.GetSnapshotAsync(ct)).GetValue<string>("json"));
        }
        await worker.StartAsync(ct);
        try
        {
            await Check("stock-PETR4");
            worker.Register("owner");
            await assets.Document("duplicate").SetAsync(Asset("PETR4"), cancellationToken: ct);
            await assets.Document("fund").SetAsync(Asset("HGLG11","FIIs"), cancellationToken: ct);
            await Check("fii-HGLG11");
            Assert.Equal((2,0), await worker.Sweep(ct));
            await assets.Document("stock").DeleteAsync(cancellationToken: ct);
            await assets.Document("duplicate").DeleteAsync(cancellationToken: ct);
            Assert.Equal((1,0), await worker.Sweep(ct));
            Assert.Equal(4,pages.Calls);
        }
        finally { await worker.StopAsync(ct); }
    }
}
