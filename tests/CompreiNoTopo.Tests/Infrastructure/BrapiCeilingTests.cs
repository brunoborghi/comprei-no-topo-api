using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A ceiling for the day across instances, a share of it for prices, and one price a day and one profile a week per ticker.
public sealed class BrapiCeilingTests : IDisposable
{
    private const string Answer = "{\"results\":[{\"regularMarketPrice\":10,\"regularMarketPreviousClose\":8,\"priceEarnings\":7.5," +
        "\"marketCap\":2000000000,\"regularMarketVolume\":900,\"defaultKeyStatistics\":{\"priceToBook\":1.5},\"dividendsData\":{\"cashDividends\":[]}}]}";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly List<MemoryCache> _caches = [];

    private static string Instant(double daysAgo) => DateTimeOffset.UtcNow.AddDays(-daysAgo).ToString("O");

    private sealed class Net(HttpStatusCode status = HttpStatusCode.OK, string body = Answer) : HttpMessageHandler
    {
        private readonly List<(Uri Uri, bool Keyed)> _asked = [];
        public double? FeedPrice { get; init; }
        public string[] Keyed { get { lock (_asked) return _asked.Where(a => a.Keyed).Select(a => a.Uri.Segments[^1]).ToArray(); } }
        public string[] Open { get { lock (_asked) return _asked.Where(a => !a.Keyed).Select(a => a.Uri.Segments[^1]).ToArray(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "brapi.dev")
            {
                lock (_asked) _asked.Add((uri, request.Headers.Authorization != null));
                return Task.FromResult(uri.AbsolutePath.EndsWith("/list", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, "{\"stocks\":[],\"availableSectors\":[]}") : Json(status, body));
            }
            return Task.FromResult(FeedPrice is { } price && uri.Host.Contains("yahoo", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\",\"previousClose\":20,\"regularMarketPrice\":" +
                    price.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}]}}")
                : new HttpResponseMessage(HttpStatusCode.BadGateway));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// Each call is a new process: only the repository is shared.
    private (MarketProxyService Market, MemoryCache Cache) Instance(Net net, InMemorySharedMarketRepository? repo,
        string? daily = null, string? quotes = null, string? key = "test-key")
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return (new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => key,
            brapiDailyBudget: () => daily, brapiQuoteBudget: () => quotes, sources: new(() => "yahoo")), cache);
    }

    public void Dispose() => _caches.ForEach(c => c.Dispose());

    /// The short cache of the quote and of the profile expires between polls.
    private static void Expire(MemoryCache cache, string ticker)
    {
        cache.Remove("quote:" + ticker);
        cache.Remove($"profile:{ticker}:{Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS") ?? ""}");
    }

    private static InMemorySharedMarketRepository Repository(BrapiSpend? spend = null) => new() { Spend = spend };

    private static void SeedQuote(InMemorySharedMarketRepository repo, string ticker, double daysAgo)
    {
        var at = Instant(daysAgo);
        var quote = new LiveQuoteEntry(ticker, 9, 1.5, "BRL", "brapi", at)
        { Clock = new("brapi", at, null, "REGULAR", at, 8, true) };
        repo.Seed(new(ticker, [], null, null, null, null)
        { Sources = new Dictionary<string, SourceCollection> { ["brapiQuote"] = new(at, Answer: JsonSerializer.Serialize(quote)) } });
    }

    private static void SeedProfile(InMemorySharedMarketRepository repo, string ticker, double daysAgo) =>
        repo.Seed(new(ticker, [], null, null, null, null)
        {
            Sources = new Dictionary<string, SourceCollection>
            {
                ["brapiProfile"] = new(Instant(daysAgo), Answer: "{\"regularMarketPrice\":9,\"priceEarnings\":6.5,\"regularMarketVolume\":900}")
            }
        });

    [Fact]
    public async Task AtTheCeilingNothingIsSentAndTheLastValueIsServedWithItsDate()
    {
        var net = new Net();
        var repo = Repository(new(Today, 30, 0));
        SeedQuote(repo, "TEST3", 2);
        SeedProfile(repo, "TEST4", 9);
        var (market, _) = Instance(net, repo);

        var quotes = await market.GetQuotesAsync(["TEST3", "TEST5"], default);
        var profile = await market.GetDynamicAssetProfileAsync("TEST4", default);
        await market.GetCorporateEventsAsync("TEST6", "1y", default);

        Assert.Empty(net.Keyed);
        Assert.Equal(30, repo.Spend!.Sent);
        var quote = Assert.Single(quotes).Value; // TEST5 has no value: absent, not zero
        Assert.Equal((9, "brapi"), (quote.Price, quote.Source));
        Assert.StartsWith(Today.AddDays(-2).ToString("yyyy-MM-dd"), quote.UpdatedAt);
        Assert.Equal(quote.UpdatedAt, quote.Clock!.CollectedAt);
        Assert.False(quote.Clock.Operational);
        Assert.Null(quote.ChangePct); // the move of another day is not today's
        Assert.Equal((9, 6.5), (profile!.Price, profile.Fundamentals.Pl));
        Assert.StartsWith(Today.AddDays(-9).ToString("yyyy-MM-dd"), profile.FetchedAt);
        Assert.Null(profile.ChangePct);
        Assert.Null(profile.Fundamentals.SessionVolumeUnits);
        // Not asking is not a failure of the source.
        Assert.Null(repo.Peek("TEST6")?.Sources?.GetValueOrDefault("brapi")?.FailedAt);
    }

    [Fact]
    public async Task TheShareOfPricesEndsBeforeTheDayOfDividends()
    {
        var net = new Net();
        var repo = Repository(new(Today, 5, 5));
        var (market, _) = Instance(net, repo);
        Assert.Empty(await market.GetQuotesAsync(["TEST3", "IFIX"], default));
        Assert.Null(await market.GetDynamicAssetProfileAsync("TEST3", default));
        Assert.Empty(net.Keyed);
        await market.GetCorporateEventsAsync("TEST4", "1y", default);
        Assert.Equal(["TEST4"], net.Keyed);
        Assert.Equal((Today, 6, 5), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
    }

    [Fact]
    public async Task PricesProfilesAndTheIndexDrawFromTheSameShare()
    {
        var net = new Net(body: Answer.Replace("\"regularMarketPrice\":10", "\"regularMarketPrice\":3000", StringComparison.Ordinal));
        var repo = Repository();
        var (market, _) = Instance(net, repo);
        await market.GetQuotesAsync(["TEST3"], default);
        await market.GetQuotesAsync(["IFIX"], default);
        await market.GetCandlesAsync("IFIX", "1y", "1d", default);
        Assert.Equal((Today, 3, 3), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
        await market.GetQuotesAsync(["TEST4"], default);
        await market.GetDynamicAssetProfileAsync("TEST5", default); // its dividends are asked outside the share
        await market.GetQuotesAsync(["TEST6"], default);
        Assert.Equal((Today, 6, 5), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
        Assert.Equal(6, net.Keyed.Length);
        Assert.DoesNotContain("TEST6", net.Keyed);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ATickerSpendsOnePriceADayWhateverCameOfIt(HttpStatusCode status)
    {
        var net = new Net(status);
        var repo = Repository();
        SeedQuote(repo, "TEST3", 1);
        var (market, cache) = Instance(net, repo);
        for (var poll = 0; poll < 3; poll++)
        {
            var quote = (await market.GetQuotesAsync(["TEST3"], default))["TEST3"];
            Assert.Equal(status == HttpStatusCode.OK ? 10 : 9, quote.Price);
            Expire(cache, "TEST3");
        }
        Assert.Equal(["TEST3"], net.Keyed);
        Assert.Equal(1, repo.Spend!.Sent); // a failed attempt was sent, and counts
        Assert.StartsWith(Today.ToString("yyyy-MM-dd"), status == HttpStatusCode.OK
            ? repo.Peek("TEST3")!.Sources!["brapiQuote"].AnsweredAt : repo.Peek("TEST3")!.Sources!["brapiQuote"].FailedAt);

        // A new process knows it from the store.
        Assert.Equal(status == HttpStatusCode.OK ? 10 : 9, (await Instance(net, repo).Market.GetQuotesAsync(["TEST3.SA"], default))["TEST3.SA"].Price);
        Assert.Equal(["TEST3"], net.Keyed);
    }

    [Fact]
    public async Task AStoredProfileServesAWeekWithTheLivePriceAndThenIsAskedOnce()
    {
        var net = new Net { FeedPrice = 22 };
        var repo = Repository();
        SeedProfile(repo, "TEST3", 6.9);
        var profile = await Instance(net, repo).Market.GetDynamicAssetProfileAsync("TEST3", default);
        Assert.Equal((22, 6.5, 10d), (profile!.Price, profile.Fundamentals.Pl, profile.ChangePct));
        Assert.StartsWith(Today.ToString("yyyy-MM-dd"), profile.FetchedAt);
        Assert.Equal(0, repo.Spend?.Quotes ?? 0);

        SeedProfile(repo, "TEST3", 7.1);
        var (market, cache) = Instance(net, repo);
        for (var poll = 0; poll < 3; poll++)
        {
            Assert.Equal(7.5, (await market.GetDynamicAssetProfileAsync("TEST3", default))!.Fundamentals.Pl);
            Expire(cache, "TEST3");
        }
        profile = await Instance(net, repo).Market.GetDynamicAssetProfileAsync("TEST3", default);
        Assert.Equal((7.5, 1.5, 2), (profile!.Fundamentals.Pl, profile.Fundamentals.Pvp, profile.Fundamentals.ValorMercadoBi));
        Assert.Equal(1, repo.Spend!.Quotes);
    }

    [Fact]
    public async Task AFailedProfileKeepsTheStoredOneAndSpendsTheWeek()
    {
        var net = new Net(HttpStatusCode.BadGateway) { FeedPrice = 22 };
        var repo = Repository();
        SeedProfile(repo, "TEST3", 10);
        for (var process = 0; process < 2; process++)
            Assert.Equal(6.5, (await Instance(net, repo).Market.GetDynamicAssetProfileAsync("TEST3", default))!.Fundamentals.Pl);
        Assert.Equal(1, repo.Spend!.Quotes);
    }

    [Fact]
    public async Task EveryShapeTriedCounts()
    {
        var net = new Net(HttpStatusCode.Forbidden);
        var repo = Repository();
        await Instance(net, repo).Market.GetQuotesAsync(["TEST3"], default);
        Assert.Equal(3, net.Keyed.Length);
        Assert.Equal((Today, 3, 3), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
        // The share ends in the middle of the attempts: the ticker was asked, and the rest is not sent.
        await Instance(net, repo).Market.GetQuotesAsync(["TEST4"], default);
        Assert.Equal(5, net.Keyed.Length);
        Assert.NotNull(repo.Peek("TEST4")!.Sources!["brapiQuote"].FailedAt);
    }

    [Fact]
    public async Task ANewUtcDayStartsAgain()
    {
        var net = new Net();
        var repo = Repository(new(Today.AddDays(-1), 30, 5));
        SeedQuote(repo, "TEST3", 1);
        var (market, cache) = Instance(net, repo);
        // The same process, closed yesterday.
        cache.Set("brapi:closed:all", Today.AddDays(-1));
        cache.Set("brapi:closed:quotes", Today.AddDays(-1));
        Assert.Equal(10, (await market.GetQuotesAsync(["TEST3"], default))["TEST3"].Price);
        Assert.Equal((Today, 1, 1), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
    }

    [Fact]
    public async Task WithoutTheKeyNothingIsCountedOrRationed()
    {
        var net = new Net();
        var repo = Repository(new(Today, 30, 5));
        await Instance(net, repo).Market.FetchBrapiCatalogAsync("TEST", "stock", null, 5, 1, default);
        var (market, cache) = Instance(net, repo, key: null);
        for (var poll = 0; poll < 2; poll++)
        {
            // The provider answers this ticker without a key.
            Assert.Equal(10, (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Price);
            Expire(cache, "PETR4");
        }
        Assert.Equal(["list", "PETR4", "PETR4"], net.Open);
        Assert.Empty(net.Keyed);
        Assert.Equal((Today, 30, 5), (repo.Spend!.Day, repo.Spend.Sent, repo.Spend.Quotes));
        Assert.Equal(0, repo.SpendCalls);
    }

    [Theory]
    [InlineData(null, null, 30, 5)]
    [InlineData("abc", "-1", 30, 5)]
    [InlineData("", "2.5", 30, 5)]
    [InlineData("8", "2", 8, 2)]
    [InlineData("3", null, 3, 3)]
    [InlineData("0", null, 0, 0)]
    [InlineData(null, "0", 30, 0)]
    public async Task TheNumbersAreConfigurable(string? daily, string? quotes, int sent, int prices)
    {
        var net = new Net();
        var repo = Repository();
        var (market, _) = Instance(net, repo, daily, quotes);
        var tickers = Enumerable.Range(0, 40).Select(i => $"T{(char)('A' + i / 26)}S{(char)('A' + i % 26)}3").ToArray();
        await market.GetQuotesAsync(tickers, default);
        Assert.Equal(prices, net.Keyed.Length);
        foreach (var ticker in tickers) await market.GetCorporateEventsAsync(ticker, "1y", default);
        Assert.Equal(sent, net.Keyed.Length);
    }

    [Fact]
    public async Task TheCountIsSharedByConcurrentProcessesAndSurvivesARestart()
    {
        var net = new Net();
        var repo = Repository();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(p => Task.Run(() => Instance(net, repo).Market
            .GetQuotesAsync(Enumerable.Range(0, 10).Select(i => $"TE{(char)('A' + p)}{(char)('A' + i)}3").ToArray(), default))));
        Assert.Equal(5, net.Keyed.Length);
        await Instance(net, repo).Market.GetQuotesAsync(["TEST3"], default);
        Assert.Equal(5, net.Keyed.Length);
    }

    [Fact]
    public async Task PollingWithoutRoomDoesNotReadTheStoreAgain()
    {
        var net = new Net();
        var repo = Repository(new(Today, 5, 5));
        SeedQuote(repo, "TEST3", 2);
        var (market, cache) = Instance(net, repo);
        for (var poll = 0; poll < 5; poll++)
        {
            Assert.Equal(["TEST3"], (await market.GetQuotesAsync(["TEST3", "TEST4"], default)).Keys);
            Expire(cache, "TEST3");
        }
        Assert.Equal(1, repo.SpendCalls);
        Assert.Equal(2, repo.DocumentReads);
    }

    [Fact]
    public async Task WithoutTheCountNothingIsSent()
    {
        var net = new Net();
        var repo = Repository();
        repo.SpendFails = true;
        SeedQuote(repo, "TEST3", 2);
        var (market, _) = Instance(net, repo);
        Assert.Equal(9, (await market.GetQuotesAsync(["TEST3"], default))["TEST3"].Price);
        await market.GetCorporateEventsAsync("TEST4", "1y", default);
        Assert.Empty(net.Keyed);
        Assert.Equal(1, repo.SpendCalls); // not insisted on for each ticker
        Assert.Null(repo.Peek("TEST3")!.Sources!["brapiQuote"].FailedAt);
    }

    [Fact]
    public async Task ARecentPriceIsStillOperationalAndAnOlderOneIsNot()
    {
        var net = new Net();
        var repo = Repository();
        SeedQuote(repo, "TEST3", 10 / 1440d);
        SeedQuote(repo, "TEST4", 2 / 24d);
        var quotes = await Instance(net, repo, quotes: "0").Market.GetQuotesAsync(["TEST3", "TEST4"], default);
        Assert.True(quotes["TEST3"].Clock!.Operational);
        Assert.False(quotes["TEST4"].Clock!.Operational);
    }

    [Fact]
    public void TheCountNeverGoesBackADay()
    {
        var ahead = new BrapiSpend(Today.AddDays(1), 30, 5);
        Assert.Null(BrapiSpend.Next(ahead, Today, false, 30, 5));
        Assert.Equal(ahead with { Sent = 31 }, BrapiSpend.Next(ahead, Today, false, 40, 5));
        Assert.Equal(new(Today, 1, 0), BrapiSpend.Next(null, Today, false, 30, 5));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task TheRealCounterHoldsUnderConcurrencyAndTheAnswerMerges()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder
        {
            ProjectId = "demo-brapi-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        FirestoreSharedMarketRepository[] processes = [new(new FirestoreDbFactory(db)), new(new FirestoreDbFactory(db))];

        var spent = new List<bool>();
        await Task.WhenAll(processes.Select(async repo =>
        {
            for (var i = 0; i < 6; i++)
            {
                var ok = await repo.TrySpendBrapiAsync(Today, i % 2 == 0, 8, 3, default);
                lock (spent) spent.Add(ok);
            }
        }));
        Assert.Equal(8, spent.Count(s => s) + (await processes[0].TrySpendBrapiAsync(Today, false, 8, 3, default) ? 1 : 0));
        Assert.True(await processes[0].TrySpendBrapiAsync(Today.AddDays(1), true, 8, 3, default));

        await processes[0].SaveCorporateEventSourcesAsync("TEST3",
            new Dictionary<string, SourceCollection> { ["brapiProfile"] = new(Instant(1), Answer: "{}") }, null, default);
        await processes[1].SaveCorporateEventSourcesAsync("TEST3",
            new Dictionary<string, SourceCollection> { ["brapiProfile"] = new(FailedAt: Instant(0)) }, null, default);
        var state = (await processes[0].GetCorporateEventsCacheDocumentAsync("TEST3", default))!.Sources!["brapiProfile"];
        Assert.Equal("{}", state.Answer);
        Assert.NotNull(state.AnsweredAt);
        Assert.NotNull(state.FailedAt);
    }
}
