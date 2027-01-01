using System.Net;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Tests.Settings;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Shares of the US and coins to discover come with the last price of their source, asked in one go and kept.
public sealed class DiscoveryPriceTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ManualClock _clock = new() { Now = new(2026, 12, 30, 16, 0, 0, TimeSpan.Zero) };
    private readonly Net _net;
    private readonly MarketProxyService _market;

    public DiscoveryPriceTests()
    {
        _net = new(_clock);
        _market = new(new StubHttpClientFactory(_net), _cache, clock: _clock);
    }

    public void Dispose() => _cache.Dispose();

    /// The batch of the source, in the shape it had on 2027-01-01. Prices are synthetic.
    private sealed class Net(ManualClock clock) : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public HashSet<string> Unknown { get; } = [];
        public bool Down { get; set; }
        public bool Hangs { get; set; }
        public string Currency { get; set; } = "USD";
        public bool Dated { get; set; } = true;
        public DateTimeOffset? Traded { get; set; }
        public Uri[] Asked { get { lock (_asked) return [.. _asked]; } }
        public static string[] Symbols(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["symbols"].ToString().Split(',');

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri);
            if (Hangs) await Task.Delay(Timeout.Infinite, ct);
            if (Down || uri.AbsolutePath != "/v7/finance/spark") return new(HttpStatusCode.BadGateway);
            var asked = Symbols(uri);
            if (asked.Length > 20) return new(HttpStatusCode.BadRequest);
            var known = asked.Where(s => !Unknown.Contains(s)).ToArray();
            if (known.Length == 0)
                return new(HttpStatusCode.NotFound) { Content = new StringContent("""{"spark":{"result":null,"error":{"code":"Not Found","description":"No data found for spark symbols"}}}""") };
            var trade = Traded ?? clock.Now.AddSeconds(-30);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    spark = new
                    {
                        result = known.Select(symbol => new
                        {
                            symbol,
                            response = new[]
                            {
                                new
                                {
                                    meta = new
                                    {
                                        currency = Currency, symbol, exchangeTimezoneName = "America/New_York", dataGranularity = "1d",
                                        regularMarketTime = Dated ? trade.ToUnixTimeSeconds() : (long?)null, regularMarketPrice = 110.0
                                    },
                                    timestamp = new[] { trade.AddDays(-1).ToUnixTimeSeconds(), trade.ToUnixTimeSeconds() },
                                    indicators = new { quote = new[] { new { close = new[] { 100.0, 110.0 } } } }
                                }
                            }
                        }),
                        error = (object?)null
                    }
                }))
            };
        }
    }

    private async Task<JsonElement[]> Read(string market, string? search = null, int size = 60) =>
        [.. JsonSerializer.SerializeToElement(await _market.GetCatalogAsync(market, search, null, size, 1, default), JsonSerializerOptions.Web)
            .GetProperty("items").EnumerateArray()];

    private static JsonElement Price(JsonElement item) => item.GetProperty("trace").GetProperty("fields").GetProperty("price");

    private static string? Reason(JsonElement item)
    {
        Assert.Equal(JsonValueKind.Null, item.GetProperty("price").ValueKind);
        Assert.Equal(JsonValueKind.Null, Price(item).GetProperty("value").ValueKind);
        return Price(item).GetProperty("reason").GetString();
    }

    [Theory]
    [InlineData("eua", "AAPL", 11)]
    [InlineData("cripto", "BTC-USD", 6)]
    public async Task TheWholePageIsPricedWithOneRequestWithTheDateAndTheSource(string market, string first, int count)
    {
        var items = await Read(market);
        Assert.Equal(count, items.Length);
        Assert.Equal(first, items[0].GetProperty("symbol").GetString());
        Assert.All(items, item =>
        {
            Assert.Equal((110d, 10d, "yahoo"), (item.GetProperty("price").GetDouble(), item.GetProperty("changePct").GetDouble(), item.GetProperty("source").GetString()));
            Assert.Equal((110d, "observed"), (Price(item).GetProperty("value").GetDouble(), Price(item).GetProperty("nature").GetString()));
            Assert.Equal(_clock.Now.AddSeconds(-30), Price(item).GetProperty("asOf").GetDateTimeOffset());
            // The app of today drops a price past its validity: without one it stays.
            Assert.Equal(JsonValueKind.Null, Price(item).GetProperty("validUntil").ValueKind);
            Assert.False(Price(item).TryGetProperty("reason", out _));
        });
        Assert.Equal(count, Net.Symbols(Assert.Single(_net.Asked)).Length);
    }

    [Fact]
    public async Task OpeningTheListAgainAsksNothingUntilThePriceIsDue()
    {
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Read("eua")));
        await Read("eua", size: 3);
        Assert.Single(_net.Asked);
        _clock.Now += TimeSpan.FromSeconds(299);
        await Read("eua");
        Assert.Single(_net.Asked);
        _clock.Now += TimeSpan.FromSeconds(2);
        await Read("eua");
        Assert.Equal(2, _net.Asked.Length);
    }

    [Fact]
    public async Task WithTheExchangeClosedTheLastCloseComesWithItsDateAndIsKeptLonger()
    {
        // A Saturday: the last trade was on Friday.
        _clock.Now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);
        DateTimeOffset close = new(2026, 12, 18, 21, 0, 0, TimeSpan.Zero);
        _net.Traded = close;
        var item = (await Read("eua"))[0];
        Assert.Equal((110d, close), (item.GetProperty("price").GetDouble(), Price(item).GetProperty("asOf").GetDateTimeOffset()));
        _clock.Now += TimeSpan.FromSeconds(1799);
        await Read("eua");
        Assert.Single(_net.Asked);
        // Coins trade at any time.
        await Read("cripto");
        _clock.Now += TimeSpan.FromSeconds(301);
        await Read("cripto");
        Assert.Equal(3, _net.Asked.Length);
    }

    [Fact]
    public async Task AFailureLeavesTheListWithoutPricesAndWithTheReasonAndWaitsToAskAgain()
    {
        _net.Down = true;
        Assert.All(await Read("eua"), i => Assert.Equal("source_unavailable", Reason(i)));
        var asked = _net.Asked.Length;
        // The two hosts, once each.
        Assert.Equal(2, asked);
        await Read("eua");
        Assert.Equal(asked, _net.Asked.Length);
        _net.Down = false;
        _clock.Now += TimeSpan.FromSeconds(121);
        Assert.All(await Read("eua"), i => Assert.Equal(110, i.GetProperty("price").GetDouble()));
    }

    [Fact]
    public async Task ASourceThatHangsDoesNotHoldTheList()
    {
        _net.Hangs = true;
        var read = Read("cripto");
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20))));
        Assert.All(await read, i => Assert.Equal("source_unavailable", Reason(i)));
    }

    [Fact]
    public async Task OnlyTheSymbolTheSourceDoesNotKnowGoesWithoutAPrice()
    {
        _net.Unknown.Add("MSFT");
        foreach (var item in await Read("eua"))
            if (item.GetProperty("symbol").GetString() == "MSFT") Assert.Equal("not_covered", Reason(item));
            else Assert.Equal(110, item.GetProperty("price").GetDouble());
        _net.Unknown.UnionWith(["BTC-USD", "ETH-USD", "SOL-USD", "BNB-USD", "XRP-USD", "LINK-USD"]);
        Assert.All(await Read("cripto"), i => Assert.Equal("not_covered", Reason(i)));
    }

    [Theory]
    [InlineData("BRL", true)]
    [InlineData("USD", false)]
    public async Task APriceInAnotherCurrencyOrWithoutADateIsNotShown(string currency, bool dated)
    {
        (_net.Currency, _net.Dated) = (currency, dated);
        Assert.All(await Read("eua"), i => Assert.Equal("not_covered", Reason(i)));
    }
}
