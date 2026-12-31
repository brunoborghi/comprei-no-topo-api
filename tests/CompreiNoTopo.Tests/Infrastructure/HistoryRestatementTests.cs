using System.Globalization;
using System.Net;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A history stored before the amounts were restated is rebuilt from the provider's own answer, never multiplied in place.
public sealed class HistoryRestatementTests : IDisposable
{
    private const int Current = MarketProxyService.AdjustedRule;
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly List<MemoryCache> _caches = [];

    private static string Day(int daysAgo) => Today.AddDays(-daysAgo).ToString("yyyy-MM-dd");
    private static string Instant(int daysAgo) => DateTimeOffset.UtcNow.AddDays(-daysAgo).ToString("O");

    /// One dividend of 0.5, already divided by the quantity event given.
    private static string Raw(int daysAgo = 300, string label = "BONIFICACAO", int bonusDaysAgo = 100) =>
        "{\"cashDividends\":[{\"rate\":0.5,\"label\":\"DIVIDENDO\",\"lastDatePrior\":\"" + Day(daysAgo) + "T03:00:00.000Z\",\"paymentDate\":\"" +
        Day(daysAgo - 10) + "T03:00:00.000Z\"}],\"stockDividends\":[{\"factor\":1.1,\"label\":\"" + label + "\",\"lastDatePrior\":\"" +
        Day(bonusDaysAgo) + "T03:00:00.000Z\"}]}";

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public string? Provider;
        public bool FeedUp = true;
        public string FeedEvents = "{}";
        public string[] Brapi { get { lock (_asked) return _asked.Where(u => u.Host == "brapi.dev").Select(u => u.Segments[^1]).ToArray(); } }
        public Uri[] Feed { get { lock (_asked) return _asked.Where(u => u.Host.Contains("yahoo", StringComparison.Ordinal)).ToArray(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri);
            var body = uri.Host == "brapi.dev" ? Provider is null ? null : "{\"results\":[{\"dividendsData\":" + Provider + "}]}"
                : uri.Host.Contains("yahoo", StringComparison.Ordinal) && FeedUp
                    ? "{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\"},\"events\":" + FeedEvents + "}]}}" : null;
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    /// Each call is a new process: only the repository is shared.
    private MarketProxyService Instance(Net net, InMemorySharedMarketRepository repo, string budget = "0")
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => "test-key", brapiBudget: () => budget, sources: new(() => "yahoo"));
    }

    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private static ServerCorporateEvent Paid(string ticker, int daysAgo, double amount, string source = "brapi") =>
        new($"{ticker}_dividend_{Day(daysAgo)}_{amount.ToString("F4", CultureInfo.InvariantCulture)}", ticker, "dividend", Day(daysAgo),
            Day(daysAgo - 10), amount, null, null, null, "BRL", source, "DIVIDENDO");

    private static CorporateEventsCacheDocument Document(string ticker, string? raw, int? version = null, int updated = 0,
        params ServerCorporateEvent[] events) =>
        new(ticker, events.Length > 0 ? events : [Paid(ticker, 300, 0.5)], Instant(updated), null, null, null, CoveredFrom: Day(3700))
        {
            Sources = raw is null ? null : new Dictionary<string, SourceCollection> { ["brapi"] = new(AnsweredAt: Instant(1)) },
            BrapiDividends = raw,
            Restatement = version
        };

    private static async Task<double[]> Amounts(MarketProxyService market, string ticker = "TEST3") =>
        (await market.GetCorporateEventsCoverageAsync([ticker], default)).Events[ticker].Select(e => e.AmountPerShare!.Value).ToArray();

    [Fact]
    public async Task AStoredAnswerRestatesTheHistoryOnceWithoutARequestToTheProvider()
    {
        var net = new Net();
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw()));

        Assert.Equal(new double[] { 0.55 }, await Amounts(Instance(net, repo)));
        Assert.Empty(net.Brapi);
        var document = repo.Peek("TEST3")!;
        Assert.Equal(Current, document.Restatement);
        Assert.Equal(0.55, Assert.Single(document.Events).AmountPerShare);
        Assert.Equal($"TEST3_dividend_{Day(300)}_0.5500", document.Events[0].Id);

        // Again, from the same answer: in a new process and in a collection of everything.
        var asked = net.Feed.Length;
        Assert.Equal(new double[] { 0.55 }, await Amounts(Instance(net, repo)));
        Assert.Equal(asked, net.Feed.Length);
        repo.Seed(repo.Peek("TEST3")! with { Restatement = null, UpdatedAt = Instant(2) });
        Assert.Equal(new double[] { 0.55 }, await Amounts(Instance(net, repo)));
        Assert.Equal(0.55, Assert.Single(repo.Peek("TEST3")!.Events).AmountPerShare);
        Assert.Empty(net.Brapi);
    }

    [Fact]
    public async Task ASingleReaderRestatesFromTheStoredAnswerWithoutSpendingTheQuota()
    {
        var net = new Net { Provider = Raw() };
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw()));
        Assert.Equal(0.55, Assert.Single(await Instance(net, repo).GetCorporateEventsAsync("TEST3", "1y", default)).AmountPerShare);
        Assert.Empty(net.Brapi);
        Assert.Equal(Current, repo.Peek("TEST3")!.Restatement);
    }

    [Fact]
    public async Task ACurrentDocumentIsServedAsItIs()
    {
        var net = new Net();
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw(), version: Current));
        Assert.Equal(new double[] { 0.5 }, await Amounts(Instance(net, repo)));
        Assert.Empty(net.Feed);
        Assert.Equal(0, repo.SaveCount);

        // A lower version is as old as none.
        repo.Seed(Document("TEST3", Raw(), version: Current - 1));
        Assert.Equal(new double[] { 0.55 }, await Amounts(Instance(net, repo)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task AFailureWithoutAStoredAnswerKeepsTheEventsAndDoesNotMarkTheDocument(int updated)
    {
        var net = new Net();
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", null, updated: updated));
        Assert.Equal(new double[] { 0.5 }, await Amounts(Instance(net, repo, "5")));
        Assert.Equal(["TEST3"], net.Brapi);
        Assert.Null(repo.Peek("TEST3")!.Restatement);
        Assert.Equal(0.5, Assert.Single(repo.Peek("TEST3")!.Events).AmountPerShare);
    }

    [Fact]
    public async Task WithoutAStoredAnswerTheCollectionIsStaggeredByTheRation()
    {
        var net = new Net { Provider = Raw() };
        var repo = new InMemorySharedMarketRepository();
        string[] tickers = ["TEST3", "TEST4", "TEST5"];
        foreach (var ticker in tickers) repo.Seed(Document(ticker, null));

        for (var reconcile = 1; reconcile <= 3; reconcile++)
        {
            await Instance(net, repo, "1").GetCorporateEventsCoverageAsync(tickers, default);
            Assert.Equal(reconcile, net.Brapi.Length);
            Assert.Equal(reconcile, tickers.Count(t => repo.Peek(t)!.Restatement == Current));
            Assert.Equal(reconcile, tickers.Count(t => repo.Peek(t)!.Events[0].AmountPerShare == 0.55));
            // The ones that wait cost nothing to the other sources either.
            Assert.Equal(reconcile, net.Feed.Length);
        }
        await Instance(net, repo, "1").GetCorporateEventsCoverageAsync(tickers, default);
        Assert.Equal(3, net.Brapi.Length);
    }

    [Fact]
    public async Task ATickerWaitingInMemoryIsRestatedWhenItsTurnComes()
    {
        var net = new Net { Provider = Raw() };
        var repo = new InMemorySharedMarketRepository();
        string[] tickers = ["TEST3", "TEST4"];
        foreach (var ticker in tickers) repo.Seed(Document(ticker, null));
        var market = Instance(net, repo, "1");
        await market.GetCorporateEventsCoverageAsync(tickers, default);
        await market.GetCorporateEventsCoverageAsync(tickers, default);
        Assert.All(tickers, t => Assert.Equal(Current, repo.Peek(t)!.Restatement));
    }

    [Fact]
    public async Task AFailedFeedDoesNotMarkTheDocumentNorSpoilTheFreshHistory()
    {
        var net = new Net { FeedUp = false };
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw()));
        var batch = await Instance(net, repo).GetCorporateEventsCoverageAsync(["TEST3"], default);
        Assert.Equal(0.55, Assert.Single(batch.Events["TEST3"]).AmountPerShare);
        Assert.Empty(batch.Failed);
        Assert.Null(repo.Peek("TEST3")!.Restatement);
    }

    [Fact]
    public async Task AnEventTheAnswerDoesNotReachStaysAndTheDocumentIsNotMarked()
    {
        var net = new Net();
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw(), null, 2, Paid("TEST3", 900, 0.4), Paid("TEST3", 300, 0.5)));
        Assert.Equal(new double[] { 0.4, 0.55 }, await Amounts(Instance(net, repo)));
        Assert.Null(repo.Peek("TEST3")!.Restatement);

        // Nothing more can be rebuilt from this answer: a fresh document is not collected again and again.
        var asked = net.Feed.Length;
        await Amounts(Instance(net, repo));
        Assert.Equal(asked, net.Feed.Length);
    }

    [Fact]
    public async Task AFeedEventOlderThanTheUsualRangeIsAskedForToo()
    {
        var old = new DateTimeOffset(Today.AddDays(-4000).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();
        var bonus = new DateTimeOffset(Today.AddDays(-99).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();
        var net = new Net
        {
            FeedEvents = "{\"dividends\":{\"a\":{\"amount\":0.2,\"date\":" + old + "}},\"splits\":{\"b\":{\"date\":" + bonus +
                ",\"numerator\":110,\"denominator\":100,\"splitRatio\":\"110:100\"}}}"
        };
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw(), null, 0, Paid("TEST3", 4000, 0.2, "yahoo"), Paid("TEST3", 300, 0.5)));
        var events = (await Instance(net, repo).GetCorporateEventsCoverageAsync(["TEST3"], default)).Events["TEST3"];
        Assert.Contains("range=max", Assert.Single(net.Feed).Query);
        Assert.Equal([0.55], events.Where(e => e.Kind == "dividend").Select(e => e.AmountPerShare!.Value));
        Assert.Equal([0.22, 0.55], repo.Peek("TEST3")!.Events.Where(e => e.Kind == "dividend").Select(e => e.AmountPerShare!.Value));
        Assert.Equal(Current, repo.Peek("TEST3")!.Restatement);
    }

    // The provider does not cover these: only the feed has something to restate.
    [Theory]
    [InlineData(0, true, null, 0)] // fresh: waits for its usual collection
    [InlineData(2, true, Current, 1)]
    [InlineData(2, false, null, 1)]
    public async Task ATickerOutsideTheProviderIsMarkedWhenTheFeedAnswers(int updated, bool up, int? version, int collections)
    {
        var paid = new DateTimeOffset(Today.AddDays(-300).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();
        var net = new Net { FeedUp = up, FeedEvents = "{\"dividends\":{\"a\":{\"amount\":0.5,\"date\":" + paid + "}}}" };
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TSTX", null, null, updated, Paid("TSTX", 300, 0.5, "yahoo")));
        await Instance(net, repo, "5").GetCorporateEventsCoverageAsync(["TSTX"], default);
        Assert.Equal(version, repo.Peek("TSTX")!.Restatement);
        Assert.Equal(collections > 0, net.Feed.Length > 0);
        Assert.Empty(net.Brapi);
    }

    [Theory]
    [InlineData("BONIFICA\u00c7\u00c3O", 0.55)]
    [InlineData(" Bonifica\u00e7\u00e3o ", 0.55)]
    [InlineData("BONIFICACA\u0303O", 0.55)]
    [InlineData("desdobramento", 0.55)]
    [InlineData("BONIFICA\u00c7\u00c3O EM A\u00c7\u00d5ES", 0.5)]
    [InlineData("CIS\u00c3O", 0.5)]
    public async Task OnlyTheCheckedKindsRestateWithOrWithoutAccents(string label, double expected)
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw(label: label)));
        Assert.Equal(new double[] { expected }, await Amounts(Instance(new Net(), repo)));
    }

    // The provider dates a quantity event by its last day with the old quantity.
    [Theory]
    [InlineData(299, 0.55)] // the day after the dividend
    [InlineData(300, 0.55)] // same last day: the dividend was still paid on the old quantity
    [InlineData(301, 0.5)] // the new quantity starts on the dividend's own day
    public async Task ABonusRestatesOnlyWhatWasPaidOnTheOldQuantity(int lastDayWithTheOldQuantity, double expected)
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(Document("TEST3", Raw(bonusDaysAgo: lastDayWithTheOldQuantity)));
        Assert.Equal(new double[] { expected }, await Amounts(Instance(new Net(), repo)));
        Assert.Equal(Current, repo.Peek("TEST3")!.Restatement);
    }

    [Fact]
    public void TheVersionIsOptionalInTheStoredDocument()
    {
        Assert.Null(FirestoreSharedMarketRepository.ParseRestatement(new Dictionary<string, object> { ["ticker"] = "TEST3" }));
        Assert.Null(FirestoreSharedMarketRepository.ParseRestatement(new Dictionary<string, object> { ["restatement"] = "1" }));
        Assert.Equal(1, FirestoreSharedMarketRepository.ParseRestatement(new Dictionary<string, object> { ["restatement"] = 1L }));
    }
}
