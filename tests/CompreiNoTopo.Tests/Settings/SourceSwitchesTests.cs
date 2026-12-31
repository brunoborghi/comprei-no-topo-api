using System.Net;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Application.UseCases.Portfolio;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

/// The switches read by the sources and by the collections, in the same instance of each service.
public sealed class SourceSwitchesTests : IDisposable
{
    private readonly LiveSettings _live = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Net _net = new();
    // Nothing listens there. What reaches it fails, and does not answer as if it were off.
    private readonly FirestoreDbFactory _store = new(new FirestoreDbBuilder
    {
        ProjectId = "demo-switches",
        Endpoint = "127.0.0.1:1",
        ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure
    }.Build());

    private sealed class Net : HttpMessageHandler, IHttpClientFactory
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Asked { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
        public bool Took(string part)
        {
            var took = Asked.Any(u => u.Contains(part, StringComparison.Ordinal));
            Asked.Clear();
            return took;
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
        _net.Dispose();
    }

    private DadosDeMercadoService Sources() => new(_net, _cache, new FirestoreInvestorFlowStore(_store), settings: _live.Settings);

    [Theory]
    [InlineData("focus", "olinda.bcb.gov.br/olinda/servico/Expectativas")]
    [InlineData("rates", "api.bcb.gov.br/dados/serie")]
    public async Task ASourceOfTheMacroPageIsAskedOnlyWhileItIsOn(string adapter, string address)
    {
        var service = Sources();
        _live.Set("market.disabledAdapters", new object[] { adapter });
        await service.GetMacroAsync(default);
        Assert.NotEmpty(_net.Asked);
        Assert.False(_net.Took(address));
        // Each choice has its own entry in the cache, so turning it on does not wait for the other to expire.
        _live.Set("market.disabledAdapters", Array.Empty<object>());
        await service.GetMacroAsync(default);
        Assert.True(_net.Took(address));
    }

    [Fact]
    public async Task TreasuryIsAskedAgainAsSoonAsItIsTurnedOn()
    {
        var service = Sources();
        _live.Set("market.disabledAdapters", new object[] { "treasury" });
        await service.GetTreasuryAsync(default);
        Assert.Empty(_net.Asked);
        _live.Set("market.disabledAdapters", Array.Empty<object>());
        await service.GetTreasuryAsync(default);
        Assert.True(_net.Took("tesourotransparente"));
    }

    [Fact]
    public async Task TheFlowOfInvestorsIsNotCollectedWhileItIsOff()
    {
        var service = Sources();
        _live.Set("market.disabledAdapters", new object[] { "flow" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SyncInvestorFlowAsync(default));
        _live.Set("market.disabledAdapters", Array.Empty<object>());
        // It goes on to the store.
        var error = await Record.ExceptionAsync(() => service.SyncInvestorFlowAsync(new(canceled: true)));
        Assert.True(error is Grpc.Core.RpcException or OperationCanceledException, error?.ToString());
    }

    [Fact]
    public async Task IndicatorsAreNeitherReadNorCollectedWhileTheyAreOff()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Market:OfficialOwners"] = "owner" }).Build();
        var jobs = new JobReservations(_store, config);
        var tables = new FundamentalsWorker(_store, _net, config, _live.Settings, NullLogger<FundamentalsWorker>.Instance);
        var official = new OfficialMarketCollector(_store, new BrazilDisclosures(_net, _cache), new EdgarDisclosures(_net, config, _cache),
            new B3OfficialMarketDataService(_net, _cache), new TreasuryPriceService(_net, _cache, new DadosDeMercadoService(_net, _cache)),
            new MarketProxyService(_net, _cache), _net, _cache, config, _live.Settings, NullLogger<OfficialMarketCollector>.Instance, PortfolioReleases.Empty);
        var market = new MarketEnrichment(tables, _store, _net, _cache, config, _live.Settings, NullLogger<MarketEnrichment>.Instance, official);
        var positions = new PortfolioFundamentalsWorker(new FirestorePortfolioRepository(_store.GetRequiredDb()), market, config, _live.Settings,
            NullLogger<PortfolioFundamentalsWorker>.Instance, official, jobs);
        _cache.Store("official:equity-PETR4", new OfficialIndicators("PETR4", "Ações BR", "synthetic", DateTimeOffset.UtcNow), TimeSpan.FromMinutes(5));

        Assert.NotNull(await official.Read("PETR4", "Ações BR", default));
        _live.Set("flags.fundamentalsEnabled", false);
        Assert.Null(await official.Read("PETR4", "Ações BR", default));
        Assert.Null(await market.Find("PETR4", null, default));
        Assert.Null(await tables.Provided("PETR4", null, default));
        Assert.False(await tables.Collect(jobs, default));
        Assert.Null(await positions.Sweep(default));
        Assert.Empty(_net.Asked);

        _live.Set("flags.fundamentalsEnabled", true);
        Assert.NotNull(await official.Read("PETR4", "Ações BR", default));
        var error = await Record.ExceptionAsync(() => positions.Sweep(new(canceled: true)));
        Assert.True(error is not null, "The collection did not reach the store.");
    }
}
