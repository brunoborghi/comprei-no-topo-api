using System.Net;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// How long the answers of the feed are kept, by the settings.
public sealed class MarketAgesTests : IDisposable
{
    private readonly ManualClock _clock = new() { Now = DateTimeOffset.UtcNow };
    private readonly MemorySettingsStore _store = new();
    private readonly Feed _feed = new();
    private readonly MemoryCache _cache;

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }

    private sealed class Feed : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"chart":{"result":[{"meta":{"currency":"USD","symbol":"AAPL","previousClose":20,"regularMarketPrice":22},"timestamp":[1,2],
                    "indicators":{"quote":[{"open":[20,21],"high":[22,23],"low":[19,20],"close":[21,22],"volume":[1,1]}]}}]}}
                    """, Encoding.UTF8, "application/json")
            });
        }
    }

    public MarketAgesTests() => _cache = new(new MemoryCacheOptions { Clock = new CacheClock(_clock) });

    public void Dispose()
    {
        _cache.Dispose();
        _feed.Dispose();
    }

    [Theory]
    [InlineData("quote", "market.yahoo.quoteSeconds", 12, 40)]
    [InlineData("minutes", "market.yahoo.quoteSeconds", 12, 40)]
    [InlineData("days", "market.yahoo.candlesSeconds", 60, 200)]
    [InlineData("profile", "market.profileSeconds", 600, 900)]
    [InlineData("events", "market.eventsSeconds", 21600, 30000)]
    public async Task AnAnswerIsKeptForTheTimeOfItsKey(string what, string key, int standard, int changed)
    {
        ISettings settings = new PlatformSettings(_store, _ => null, _clock, NullLogger<PlatformSettings>.Instance);
        var market = new MarketProxyService(new StubHttpClientFactory(_feed), _cache, clock: _clock, settings: settings);
        Task Read() => what switch
        {
            "quote" => market.GetQuotesAsync(["AAPL"], default),
            "minutes" => market.GetCandlesAsync("AAPL", "1d", "5m", default),
            "days" => market.GetCandlesAsync("AAPL", "1y", "1d", default),
            "profile" => market.GetDynamicAssetProfileAsync("AAPL", default),
            _ => market.GetCorporateEventsAsync("AAPL", "5y", default)
        };
        async Task Kept(int seconds)
        {
            await Read();
            var asked = _feed.Asked;
            Assert.True(asked > 0);
            _clock.Now += TimeSpan.FromSeconds(seconds - 1);
            await Read();
            Assert.Equal(asked, _feed.Asked);
            _clock.Now += TimeSpan.FromSeconds(1);
            await Read();
            Assert.True(_feed.Asked > asked);
        }
        await Kept(standard);
        _clock.Now += TimeSpan.FromDays(1);
        _store.Set(key, (decimal)changed);
        settings.Accept(_store.Stored);
        await Kept(changed);
    }
}
