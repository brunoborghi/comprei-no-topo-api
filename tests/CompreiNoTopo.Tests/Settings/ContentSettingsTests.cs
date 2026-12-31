using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

/// The lists and the times of news and macro that the platform can change.
public sealed class ContentSettingsTests : IDisposable
{
    private readonly MemorySettingsStore _store = new();
    private readonly ManualClock _clock = new();
    private readonly ISettings _settings;
    private readonly MemoryCache _cache;
    private readonly Net _net = new();

    public ContentSettingsTests()
    {
        _settings = new PlatformSettings(_store, _ => null, _clock, NullLogger<PlatformSettings>.Instance);
        _cache = new(new MemoryCacheOptions { Clock = new CacheClock(_clock) });
    }

    public void Dispose() => _cache.Dispose();

    private sealed class CacheClock(TimeProvider clock) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }

    private sealed class Net : HttpMessageHandler, IHttpClientFactory
    {
        private readonly List<Uri> _asked = [];
        public HttpClient CreateClient(string name) => new(this, false);
        public string[] Asked(string host) { lock (_asked) return [.. _asked.Where(u => u.Host.Contains(host)).Select(u => u.PathAndQuery)]; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_asked) _asked.Add(request.RequestUri!);
            var body = request.RequestUri!.Host switch
            {
                "news.google.com" => "<rss><channel></channel></rss>",
                "brapi.dev" => """{"results":[]}""",
                _ => null
            };
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = new StringContent(body ?? "") });
        }
    }

    private async Task Save(string key, object value)
    {
        _store.Set(key, value);
        _clock.Now += TimeSpan.FromSeconds(61);
        await _settings.RefreshAsync(default);
    }

    [Fact]
    public async Task OneNewsQueryMakesOneSearchAlwaysEncoded()
    {
        var service = new NewsAndLogoService(_net, _cache, settings: _settings);
        await service.GetNewsAsync(new FeedWindow([]), default);
        Assert.Equal(2, _net.Asked("google").Length);
        await Save("lists.newsQueries", new object[] { "Inflação e juros" });
        await service.GetNewsAsync(new FeedWindow([]), default);
        Assert.Equal("/rss/search?q=Infla%C3%A7%C3%A3o%20e%20juros&hl=pt-BR&gl=BR&ceid=BR:pt-419", Assert.Single(_net.Asked("google")[2..]));
    }

    [Fact]
    public async Task ANewsQueryThatCouldChangeTheAddressIsRefused()
    {
        await Save("lists.newsQueries", new object[] { "Selic&hl=en" });
        await new NewsAndLogoService(_net, _cache, settings: _settings).GetNewsAsync(new FeedWindow([]), default);
        Assert.Equal(2, _net.Asked("google").Length);
        Assert.DoesNotContain(_net.Asked("google"), q => q.Contains("hl=en"));
    }

    [Fact]
    public async Task TheNewsOfTheMainSourceAreKeptForTheConfiguredTime()
    {
        await Save("market.newsSeconds", 600m);
        var client = new BrapiClient(_net, new(_cache), () => "test-key");
        var reader = new BrapiNewsReader(client, new(client), _cache, clock: _clock, settings: _settings);
        async Task<int> After(int seconds)
        {
            _clock.Now += TimeSpan.FromSeconds(seconds);
            Assert.True((await reader.ReadAsync([], null, null, default)).Complete);
            return _net.Asked("brapi").Length;
        }
        Assert.Equal((1, 1, 2), (await After(0), await After(599), await After(2)));
    }

    [Fact]
    public async Task TheMacroReadingIsKeptForTheConfiguredTime()
    {
        await Save("market.macroSeconds", 300m);
        var service = new DadosDeMercadoService(_net, _cache, settings: _settings);
        async Task<int> After(int seconds)
        {
            _clock.Now += TimeSpan.FromSeconds(seconds);
            await service.GetMacroAsync(default);
            return _net.Asked("olinda").Length;
        }
        Assert.Equal((1, 1, 2), (await After(0), await After(299), await After(2)));
    }

    [Fact]
    public async Task TheAssetsToDiscoverAreTheConfiguredOnesInTheirOrder()
    {
        var market = new MarketProxyService(_net, _cache, settings: _settings);
        async Task<(string Ticker, string Name, string Class)[]> Of(string filter) =>
            [.. JsonSerializer.SerializeToElement(await market.GetCatalogAsync(filter, null, null, 60, 1, default), JsonSerializerOptions.Web)
                .GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("displayTicker").GetString()!, i.GetProperty("name").GetString()!, i.GetProperty("assetClass").GetString()!))];
        Assert.Equal(["AAPL", "MSFT", "NVDA", "GOOGL", "AMZN", "META", "VOO", "SCHD", "QQQ", "O", "KO"], (await Of("eua")).Select(i => i.Ticker));
        Assert.Equal(["BTC", "ETH", "SOL", "BNB", "XRP", "LINK"], (await Of("cripto")).Select(i => i.Ticker));

        await Save("lists.discovery", new object[] { "ADA-USD", "TSLA", "KO", "BTC-USD", "PETR4", "^BVSP", "USDBRL=X" });
        // A symbol the code does not know has its own code as the name: nothing is made up.
        Assert.Equal([("TSLA", "TSLA", "Stocks EUA"), ("KO", "The Coca-Cola Company", "Stocks EUA")], await Of("eua"));
        Assert.Equal([("ADA", "ADA", "Cripto"), ("BTC", "Bitcoin", "Cripto")], await Of("cripto"));
    }
}
