using System.Net;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// One dividends request per ticker a day, a ration per reconcile, and a failure that never reads as "no dividends".
public sealed class BrapiDailyAnswerTests : IDisposable
{
    private const string Empty = "{\"results\":[{\"dividendsData\":{\"cashDividends\":[],\"stockDividends\":[]}}]}";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly List<MemoryCache> _caches = [];

    private static string Day(int daysAgo) => Today.AddDays(-daysAgo).ToString("yyyy-MM-dd");
    private static string Instant(int daysAgo) => DateTimeOffset.UtcNow.AddDays(-daysAgo).ToString("O");

    private static string Paid(int daysAgo, double rate) => "{\"results\":[{\"dividendsData\":{\"cashDividends\":[{\"rate\":" +
        rate.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"label\":\"DIVIDENDO\",\"lastDatePrior\":\"" + Day(daysAgo) +
        "T03:00:00.000Z\",\"paymentDate\":\"" + Day(daysAgo - 10) + "T03:00:00.000Z\"}],\"stockDividends\":[]}}]}";

    /// PlainPrice answers the shape without parameters, whatever the rest of the provider says.
    private sealed class Net(Func<string, (HttpStatusCode Status, string Body)> provider, bool plainPrice = false) : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public string[] Asked { get { lock (_asked) return _asked.Select(u => u.Segments[^1]).ToArray(); } }
        public Uri[] Uris { get { lock (_asked) return _asked.ToArray(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "brapi.dev")
            {
                lock (_asked) _asked.Add(uri);
                var (status, body) = plainPrice && uri.Query.Length == 0
                    ? (HttpStatusCode.OK, "{\"results\":[{\"regularMarketPrice\":10}]}") : provider(uri.Segments[^1]);
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(uri.Host.Contains("yahoo", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\"}}]}}") }
                : new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }

    /// Each call is a new process: only the repository is shared.
    private MarketProxyService Instance(Net net, InMemorySharedMarketRepository repo, string? budget = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => "test-key", brapiBudget: () => budget, sources: new(() => "yahoo"));
    }

    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private static ServerCorporateEvent Stored(string ticker, int daysAgo, double amount) =>
        new($"{ticker}-{daysAgo}", ticker, "dividend", Day(daysAgo), Day(daysAgo - 10), amount, null, null, null, "BRL", "brapi", "DIVIDENDO");

    private static CorporateEventsCacheDocument Document(string ticker, int? answered, int? failed = null, int updated = 0) =>
        new(ticker, [Stored(ticker, 200, 1)], Instant(updated), null, null, null, CoveredFrom: Day(4000))
        {
            Sources = new Dictionary<string, SourceCollection>
            {
                ["brapi"] = new(answered is { } a ? Instant(a) : null, failed is { } f ? Instant(f) : null)
            }
        };

    [Fact]
    public async Task EveryReaderOfTheDayReusesOneAnswerAcrossInstances()
    {
        var net = new Net(_ => (HttpStatusCode.OK, Paid(100, 0.5)));
        var repo = new InMemorySharedMarketRepository();

        var first = await Instance(net, repo).GetCorporateEventsAsync("TEST3", "1y", default);
        Assert.Equal(0.5, Assert.Single(first).AmountPerShare);
        Assert.Equal(["TEST3"], net.Asked);
        Assert.NotNull(repo.Peek("TEST3")!.Sources!["brapi"].AnsweredAt);

        var other = Instance(net, repo);
        Assert.Equal(first, (await other.GetCorporateEventsCoverageAsync(["TEST3"], default)).Events["TEST3"]);
        Assert.Equal(first, await other.GetCorporateEventsAsync("TEST3", "1y", default, bypassCache: true));
        var probe = await Instance(net, repo).ProbeBrapiDividendsAsync("TEST3", default);
        Assert.Equal("ok", probe.Status);
        Assert.Equal(first, probe.Events);
        Assert.Equal(["TEST3"], net.Asked);
    }

    [Fact]
    public async Task SimultaneousReadersShareTheRequest()
    {
        var net = new Net(_ => (HttpStatusCode.OK, Paid(100, 0.5)));
        var market = Instance(net, new InMemorySharedMarketRepository());
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => market.GetCorporateEventsAsync("TEST3", "1y", default))));
        Assert.Equal(["TEST3"], net.Asked);
    }

    [Fact]
    public async Task TheRationGoesToTheHeldTickerLongestWithoutAnAnswerAndTheRestWaits()
    {
        var net = new Net(_ => (HttpStatusCode.OK, Paid(100, 0.5)));
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", answered: 2));
        repo.Seed(Document("TEST4", answered: 9));
        repo.Seed(Document("TEST5", answered: 5));
        repo.Seed(Document("TEST6", answered: null)); // sold: never answered, but not held
        repo.Seed(Document("TEST7", answered: 0)); // already answered today
        string[] tickers = ["TEST3", "TEST4", "TEST5", "TEST6", "TEST7"];
        var held = new HashSet<string> { "TEST3", "TEST4", "TEST5", "TEST7" };

        var batch = await Instance(net, repo, "2").GetCorporateEventsCoverageAsync(tickers, default, held);

        Assert.Equal(["TEST4", "TEST5"], net.Asked.Order());
        Assert.Equal(5, batch.Events.Count);
        Assert.Empty(batch.Failed);
        // Over the ration: the stored events stay and nothing is recorded as an answer or as a failure.
        Assert.Equal(1, Assert.Single(batch.Events["TEST3"]).AmountPerShare);
        Assert.StartsWith(Day(2), repo.Peek("TEST3")!.Sources!["brapi"].AnsweredAt);
        Assert.Null(repo.Peek("TEST3")!.Sources!["brapi"].FailedAt);
        // The older stored event is outside the window of the new answer.
        Assert.Equal([1d, 0.5], batch.Events["TEST4"].Select(e => e.AmountPerShare!.Value));

        await Instance(net, repo, "2").GetCorporateEventsCoverageAsync(tickers, default, held);
        Assert.Equal(["TEST3", "TEST6"], net.Asked.Skip(2).Order());
        await Instance(net, repo, "2").GetCorporateEventsCoverageAsync(tickers, default, held);
        Assert.Equal(4, net.Asked.Length);
    }

    [Fact]
    public async Task ATickerOverTheRationIsAskedByTheNextReconcileOfTheSameInstance()
    {
        var net = new Net(_ => (HttpStatusCode.OK, Paid(100, 0.5)));
        var market = Instance(net, new InMemorySharedMarketRepository(), "1");
        await market.GetCorporateEventsCoverageAsync(["TEST3", "TEST4"], default);
        Assert.Single(net.Asked);
        var batch = await market.GetCorporateEventsCoverageAsync(["TEST3", "TEST4"], default);
        Assert.Equal(["TEST3", "TEST4"], net.Asked.Order());
        Assert.Equal(2, batch.Events.Count);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("abc", 10)]
    [InlineData("-1", 10)]
    [InlineData("0", 0)]
    [InlineData("3", 3)]
    public async Task TheRationIsConfigurable(string? budget, int expected)
    {
        var net = new Net(_ => (HttpStatusCode.OK, Empty));
        var tickers = Enumerable.Range(0, 12).Select(i => $"TES{(char)('A' + i)}3").ToArray();
        await Instance(net, new InMemorySharedMarketRepository(), budget).GetCorporateEventsCoverageAsync(tickers, default);
        Assert.Equal(expected, net.Asked.Length);
    }

    [Theory]
    [InlineData(0)] // the rest of the history is fresh
    [InlineData(2)] // everything is collected again
    public async Task AFailureKeepsTheStoredEventsIsRecordedAndGoesFirstTheNextDay(int updated)
    {
        var net = new Net(_ => (HttpStatusCode.BadGateway, ""));
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", answered: 3, updated: updated));

        var batch = await Instance(net, repo).GetCorporateEventsCoverageAsync(["TEST3"], default);

        Assert.Equal(1, Assert.Single(batch.Events["TEST3"]).AmountPerShare);
        var document = repo.Peek("TEST3")!;
        Assert.Equal(1, Assert.Single(document.Events).AmountPerShare);
        Assert.StartsWith(Day(3), document.Sources!["brapi"].AnsweredAt);
        Assert.StartsWith(Day(0), document.Sources["brapi"].FailedAt);
        // The day's request is spent, in this instance and in the next one.
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["TEST3"], default);
        Assert.Single(net.Asked);
        Assert.Equal("error", (await Instance(net, repo).ProbeBrapiDividendsAsync("TEST3", default)).Status);
        Assert.Single(net.Asked);

        // The next day: the one that failed yesterday is ahead of the one that answered yesterday.
        repo.Seed(Document("TEST3", answered: 4, failed: 1));
        repo.Seed(Document("TEST4", answered: 1));
        await Instance(net, repo, "1").GetCorporateEventsCoverageAsync(["TEST4", "TEST3"], default);
        Assert.Equal("TEST3", net.Asked[^1]);
    }

    [Fact]
    public async Task AnEmptyAnswerIsAnAnswerAndAMissingListIsNotAnEmptyOne()
    {
        var net = new Net(t => (HttpStatusCode.OK, t == "TEST3" ? Empty : "{\"results\":[{\"regularMarketPrice\":10,\"dividendsData\":null}]}"));
        var repo = new InMemorySharedMarketRepository();
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["TEST3", "TEST4"], default);

        foreach (var ticker in new[] { "TEST3", "TEST4" })
        {
            Assert.StartsWith(Day(0), repo.Peek(ticker)!.Sources!["brapi"].AnsweredAt);
            Assert.Null(repo.Peek(ticker)!.Sources!["brapi"].FailedAt);
            Assert.Empty(repo.Peek(ticker)!.Events);
        }
        Assert.Contains("cashDividends", repo.Peek("TEST3")!.BrapiDividends);
        Assert.Equal("{}", repo.Peek("TEST4")!.BrapiDividends);
        Assert.Equal("empty", (await Instance(net, repo).ProbeBrapiDividendsAsync("TEST3", default)).Status);
        Assert.Equal(2, net.Asked.Length);
    }

    [Fact]
    public async Task TheOtherSourcesAreRecordedToo()
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", answered: 3, updated: 2));
        await Instance(new Net(_ => (HttpStatusCode.OK, Empty)), repo).GetCorporateEventsAsync("TEST3", "1y", default);
        Assert.StartsWith(Day(0), repo.Peek("TEST3")!.Sources!["yahoo"].AnsweredAt);
        // An empty answer does not erase what was stored.
        Assert.Single(repo.Peek("TEST3")!.Events);
    }

    [Fact]
    public async Task ARefusalForOneTickerDoesNotChangeTheShapeForAnother()
    {
        var net = new Net(t => t == "TEST3" ? (HttpStatusCode.Forbidden, "{}") : (HttpStatusCode.OK, Paid(100, 0.5)), plainPrice: true);
        var repo = new InMemorySharedMarketRepository();
        var market = Instance(net, repo);
        // The quote walks to the plain shape and learns it. Dividends must not inherit that.
        Assert.Equal(10, (await market.GetQuotesAsync(["TEST3"], default))["TEST3"].Price);
        Assert.Equal(["TEST3", "TEST3", "TEST3"], net.Asked);
        Assert.DoesNotContain(net.Uris, u => u.Query.Contains("dividends", StringComparison.Ordinal));
        await market.GetCorporateEventsAsync("TEST3", "1y", default);
        var other = await market.GetCorporateEventsAsync("TEST4", "1y", default);

        Assert.Single(other);
        var dividends = net.Uris.Where(u => u.Query.Contains("dividends=true", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["TEST3", "TEST4"], dividends.Select(u => u.Segments[^1]));
        Assert.Equal(dividends[0].Query, dividends[1].Query);
        Assert.NotNull(repo.Peek("TEST3")!.Sources!["brapi"].FailedAt);
    }

    [Fact]
    public async Task TheEventCarriesTheRecordDateOnlyWhenTheProviderGaveIt()
    {
        var body = "{\"results\":[{\"dividendsData\":{\"cashDividends\":[" +
            $"{{\"rate\":0.5,\"label\":\"DIVIDENDO\",\"lastDatePrior\":\"{Day(100)}T03:00:00.000Z\",\"paymentDate\":\"{Day(90)}T03:00:00.000Z\"}}," +
            $"{{\"rate\":0.7,\"label\":\"DIVIDENDO\",\"paymentDate\":\"{Day(40)}T03:00:00.000Z\"}}]}}}}]}}";
        var repo = new InMemorySharedMarketRepository();
        var events = await Instance(new Net(_ => (HttpStatusCode.OK, body)), repo).GetCorporateEventsAsync("TEST3", "1y", default);
        Assert.Equal([Day(100), Day(40)], events.Select(e => e.ExDate));
        Assert.Equal([Today.AddDays(-100), null], events.Select(e => e.RecordDate));
        Assert.Equal(events, repo.Peek("TEST3")!.Events);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task CollectionStateMergesIntoTheRealDocumentWithoutTouchingItsEvents()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder
        {
            ProjectId = "demo-brapi-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));

        // A document written before the state existed.
        await repo.SaveCorporateEventHistoryAsync("TEST3", [Stored("TEST3", 200, 1)], Today.AddYears(-10), default);
        var old = (await repo.GetCorporateEventsCacheDocumentAsync("TEST3", default))!;
        Assert.Null(old.Sources);
        Assert.Null(old.BrapiDividends);

        await repo.SaveCorporateEventSourcesAsync("TEST3",
            new Dictionary<string, SourceCollection> { ["brapi"] = new(AnsweredAt: Instant(1)), ["yahoo"] = new(AnsweredAt: Instant(1)) }, "{}", default);
        await repo.SaveCorporateEventSourcesAsync("TEST3",
            new Dictionary<string, SourceCollection> { ["brapi"] = new(FailedAt: Instant(0)) }, null, default);
        var document = (await repo.GetCorporateEventsCacheDocumentAsync("TEST3", default))!;
        Assert.StartsWith(Day(1), document.Sources!["brapi"].AnsweredAt);
        Assert.StartsWith(Day(0), document.Sources["brapi"].FailedAt);
        Assert.StartsWith(Day(1), document.Sources["yahoo"].AnsweredAt);
        Assert.Equal("{}", document.BrapiDividends);
        Assert.Equal(old.Events, document.Events);
        Assert.Equal((old.UpdatedAt, old.CoveredFrom), (document.UpdatedAt, document.CoveredFrom));

        // The state survives a later write of the history, and a ticker without events is still readable.
        await repo.SaveCorporateEventHistoryAsync("TEST3", [Stored("TEST3", 100, 2)], null, default);
        Assert.NotNull((await repo.GetCorporateEventsCacheDocumentAsync("TEST3", default))!.Sources!["brapi"].FailedAt);
        await repo.SaveCorporateEventSourcesAsync("TEST4",
            new Dictionary<string, SourceCollection> { ["brapi"] = new(FailedAt: Instant(0)) }, null, default);
        Assert.Empty((await repo.ReadDividendBaseAsync("TEST4", default))!.Events);
    }

    [Fact]
    public void CollectionStateIsOptionalInTheStoredDocument()
    {
        Assert.Null(FirestoreSharedMarketRepository.ParseSources(new Dictionary<string, object> { ["ticker"] = "TEST3" }));

        var sources = new Dictionary<string, SourceCollection> { ["brapi"] = new(FailedAt: Instant(0)), ["yahoo"] = new(AnsweredAt: Instant(0)) };
        var merged = FirestoreSharedMarketRepository.SourcesPayload("TEST3", sources, null, exists: true);
        Assert.Equal(["sources", "ticker"], merged.Keys.Order());
        Assert.Equal(sources, FirestoreSharedMarketRepository.ParseSources(merged));
        // The merge must not erase the last answer when only the failure is known.
        var brapi = ((IDictionary<string, object>)merged["sources"])["brapi"];
        Assert.Equal(["failedAt"], ((IDictionary<string, object>)brapi).Keys);

        var created = FirestoreSharedMarketRepository.SourcesPayload("TEST3", sources, "{}", exists: false);
        Assert.Equal(0, created["eventsCount"]);
        Assert.Equal("{}", created["brapiDividends"]);
    }
}
