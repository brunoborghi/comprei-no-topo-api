using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// News, results calendar, insiders, shareholders, options and futures. The answers are the recorded ones, but for the news
// and the curve of DI1: these ask for a key, and their answers here follow the schema the provider publishes.
public sealed class BrapiFollowUpClientTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly List<string> _asked = [];

    public void Dispose() => _cache.Dispose();

    private sealed class Provider(List<string> asked, Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (asked) asked.Add(path);
            var (status, body) = answer(path);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private BrapiClient Answering(string body, HttpStatusCode status = HttpStatusCode.OK) => Answering(_ => (status, body));

    private BrapiClient Answering(Func<string, (HttpStatusCode, string)> answer) =>
        new(new StubHttpClientFactory(new Provider(_asked, answer)), new(_cache, _repo), () => "test-key");

    private static readonly DateOnly From = new(2026, 11, 1), To = new(2026, 11, 30);

    private const string Story = """
        {"id":"n1","slug":"s","url":"https://example.test/n1","title":"Synthetic","description":null,"summary":"Two lines.","image":null,
        "keyPoints":["One","Two"],"article":null,"eventType":"earnings","scope":"company","sentiment":{"label":"mixed","score":-0.2},"importance":4,
        "topics":[],"assets":[{"ticker":"TEST4","tickers":["TEST3","TEST4"],"name":"Synthetic","type":"stock","relevance":"primary","sentiment":null,"reason":null}],
        "sources":[{"name":"Paper","title":"T","url":"https://example.org/a","publishedAt":"2026-11-06T12:00:00Z"},{"name":"Other","title":"T","url":"https://example.org/b","publishedAt":"2026-11-06T13:00:00Z"}],
        "publishedAt":"2026-11-06T12:00:00Z","updatedAt":"2026-11-06T14:00:00Z","articleWrittenAt":null}
        """;

    [Fact]
    public async Task TheNewsComeByTickerInBatchesOrForTheWholeMarketAndNeverWithTheArticle()
    {
        var client = Answering($$"""{"results":[{{Story}},{"id":"n2","title":"Bare"}],"nextCursor":"next","requestedAt":"2026-11-06T15:00:00Z","took":1}""");
        var news = await client.NewsAsync(["TEST4.SA", "TEST3"], From, To, default);
        Assert.Empty(news.Failed);
        Assert.Equal(2, news.Rows.Count);
        var story = news.Rows[0];
        Assert.True(story is { Id: "n1", Title: "Synthetic", Summary: "Two lines.", EventType: "earnings", Importance: 4, Sentiment: { Label: "mixed", Score: -0.2 }, PublishedAt: "2026-11-06T12:00:00Z" });
        Assert.Equal(["One", "Two"], story.KeyPoints!);
        Assert.Equal(["Paper", "Other"], story.Sources!.Select(s => s.Name));
        Assert.Equal(["TEST3", "TEST4"], Assert.Single(story.Assets!).Tickers!);
        // What the source left out is absent.
        Assert.True(news.Rows[1] is { Summary: null, KeyPoints: null, EventType: null, Importance: null, Sentiment: null, Sources: null, Assets: null });

        Assert.Equal(2, (await client.MarketNewsAsync(null, null, default)).Value!.Count);
        Assert.Equal(["/api/v2/news?tickers=TEST4,TEST3&from=2026-11-01&to=2026-11-30&limit=50&includeArticle=false",
            "/api/v2/news/market?limit=50&includeArticle=false"], _asked);

        _asked.Clear();
        await client.NewsAsync(Enumerable.Range(0, 21).Select(i => $"T{i:000}3"), null, null, default);
        Assert.Equal(2, _asked.Count);
        Assert.Equal(["TEST3"], (await Answering("{}", HttpStatusCode.BadRequest).NewsAsync(["TEST3"], null, null, default)).Failed);
    }

    [Fact]
    public async Task TheResultsCalendarSaysWhatWasPublishedAndWhatIsOnlyScheduled()
    {
        var calendar = await Answering(Recorded("stocks-earnings-calendar.PETR4")).EarningsCalendarAsync(["PETR4"], new(2026, 1, 1), new(2027, 6, 30), default);
        Assert.Equal("/api/v2/stocks/earnings-calendar?symbols=PETR4&from=2026-01-01&to=2027-06-30&page=1&limit=100", Assert.Single(_asked));
        Assert.Empty(calendar.Failed);
        Assert.Equal(6, calendar.Rows.Count);
        Assert.True(calendar.Rows.Single(r => r is { FiscalYear: 2025, FiscalPeriod: "FY" }) is
        { Status: "published", DateStatus: "confirmed", Date: "2026-03-05", ReportedDate: "2026-03-05", PeriodEnd: "2025-12-31", CallDate: null, DateChanges.Count: 0 });
        Assert.True(calendar.Rows.Single(r => r is { FiscalYear: 2026, FiscalPeriod: "FY" }) is { Status: "scheduled", Date: "2027-03-04", ReportedDate: null });
        Assert.All(calendar.Rows, r => Assert.Contains("PETR4", r.Tickers!));
    }

    /// These two routes page with hasMore, unlike the older ones.
    [Fact]
    public async Task EveryPageOfTheResultsCalendarIsRead()
    {
        static string Page(int page, bool more) => $$$"""{"results":[{"id":"{{{page}}}","tickers":["TEST3"]}],"pagination":{"page":{{{page}}},"limit":100,"total":101,"hasMore":{{{(more ? "true" : "false")}}}}}""";
        var calendar = await Answering(path => (HttpStatusCode.OK, path.Contains("page=1", StringComparison.Ordinal) ? Page(1, true) : Page(2, false)))
            .EarningsCalendarAsync(["TEST3"], From, To, default);
        Assert.Equal(["1", "2"], calendar.Rows.Select(r => r.Id));
        // Half of it must not pass for the whole.
        var broken = await Answering(path => path.Contains("page=1", StringComparison.Ordinal) ? (HttpStatusCode.OK, Page(1, true)) : (HttpStatusCode.BadRequest, "{}"))
            .EarningsCalendarAsync(["TEST3"], From, To, default);
        Assert.Equal((0, "TEST3"), (broken.Rows.Count, Assert.Single(broken.Failed)));
    }

    [Fact]
    public async Task TheInsiderNumbersComeAsTextAndAnUnreadableOneIsAbsent()
    {
        var insiders = await Answering(Recorded("stocks-insider-transactions.PETR4")).InsiderTransactionsAsync(["PETR4"], new(2026, 6, 1), new(2026, 11, 30), 1, default);
        Assert.Equal("/api/v2/stocks/insider-transactions?symbols=PETR4&startDate=2026-06-01&endDate=2026-11-30&page=1&limit=100", Assert.Single(_asked));
        var data = Assert.Single(insiders.Rows).Data!;
        Assert.True(data is { DisclosureLevel: "roleGroup", LatestReportDate: "2026-11-01", Transactions.Count: 44, Pagination: { Total: 44, HasMore: false } });
        var bought = data.Transactions![0];
        Assert.True(bought is { RoleGroup: "director", Direction: "credit", MovementType: "Compra à vista", SecurityType: "Ações", SecurityClass: "ON", TransactionDate: "2026-11-30" });
        Assert.Equal((500m, 46.81404m, 23407.02m), (BrapiNumber.Of(bought.Quantity), BrapiNumber.Of(bought.UnitPrice), BrapiNumber.Of(bought.Volume)));
        // Taking office is a credit and leaving is a debit: neither is a purchase or a sale.
        Assert.Contains(data.Transactions, t => t is { Direction: "credit", MovementType: "Posse" });
        Assert.Contains(data.Transactions, t => t is { Direction: "debit", MovementType: "Desligamento/saída" });
    }

    [Theory]
    [InlineData("-12.5", -12.5)]
    [InlineData("0", 0d)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("n/d", null)]
    [InlineData("1,5", null)]
    [InlineData("1e400", null)]
    public void ANumberWrittenAsTextIsReadOrAbsentNeverZero(string? text, double? expected) =>
        Assert.Equal((decimal?)expected, BrapiNumber.Of(text));

    [Fact]
    public async Task TheShareholdersComeWithTheFreeFloatAndTheCounts()
    {
        var owners = Assert.Single((await Answering(Recorded("stocks-shareholders.PETR4")).ShareholdersAsync(["PETR4"], default)).Rows).Data!;
        Assert.Equal("/api/v2/stocks/shareholders?symbols=PETR4", Assert.Single(_asked));
        Assert.True(owners is { Filing.ReferenceDate: "2026-12-31", FreeFloat.TotalPercent: 61.212, HolderCounts: { Individuals: 1175160, Companies: 5987, Institutions: 2628 }, Shareholders.Count: 5 });
        Assert.True(owners.Shareholders![0] is { Kind: "government", IsController: true, TotalPercent: 29.021, CommonPercent: 50.26, PreferredPercent: 0 });
        // A company the provider does not know is an empty answer.
        Assert.True(await Answering("{}", HttpStatusCode.NotFound).ShareholdersAsync(["TEST3"], default) is { Rows.Count: 0, Failed.Count: 0 });
    }

    private static readonly DateOnly Expiration = new(2027, 1, 15), Session = new(2026, 12, 29);

    [Fact]
    public async Task TheOptionsAreReadInTheirFourRoutes()
    {
        var expirations = (await Answering(Recorded("options-expirations.PETR4")).OptionExpirationsAsync("PETR4.SA", default)).Value!;
        Assert.Equal((28, "2026-12-30"), (expirations.Expirations!.Count, expirations.Expirations[0]));

        var chain = (await Answering(Recorded("options-chain.PETR4")).OptionChainAsync("PETR4", Expiration, Session, default)).Value!;
        Assert.True(chain is { Date: "2026-12-29", ExpirationDate: "2027-01-15", Series.Count: 32 });
        Assert.True(chain.Series![0] is { Symbol: "PETRA201", Side: "call", OptionStyle: "european", Strike: 16.69, Close: 25.55, Trades: 1, Volume: 1000, OpenInterest: 32400 });

        var analytics = (await Answering(Recorded("options-analytics.PETR4")).OptionAnalyticsAsync("PETR4", Expiration, null, default)).Value!;
        Assert.True(analytics is { Date: "2026-12-29", Analytics.Count: 17 });
        Assert.True(analytics.Analytics![0] is { Symbol: "PETRA201", UnderlyingPrice: 42.11, ImpliedVolatility: 1.7652587, Delta: > 0 and < 1, Gamma: > 0, Theta: < 0, Vega: > 0, NullReason: null });
        var absent = analytics.Analytics.Where(a => a.NullReason != null).ToArray();
        Assert.Equal(8, absent.Length);
        Assert.All(absent, a => Assert.True(a is { ImpliedVolatility: null, Delta: null, Gamma: null, Theta: null, Vega: null }));

        var rank = Assert.Single((await Answering(Recorded("options-iv-rank.PETR4")).IvRankAsync("PETR4", default)).Value!);
        Assert.True(rank is { Underlying: "PETR4", Date: "2026-12-29", Iv: 0.2739, IvRank: 0.2673, IvPercentile: 0.1057, WindowDays: 247, Reason: null });

        Assert.Equal(["/api/v2/options/expirations?underlying=PETR4", "/api/v2/options/chain?underlying=PETR4&expirationDate=2027-01-15&date=2026-12-29",
            "/api/v2/options/analytics?underlying=PETR4&expirationDate=2027-01-15&limit=500", "/api/v2/options/iv-rank?underlying=PETR4"], _asked);
    }

    [Fact]
    public async Task AnAssetWithoutOptionsIsAnAnswerAndARefusalIsNot()
    {
        var none = Answering("{}", HttpStatusCode.NotFound);
        Assert.True(await none.OptionExpirationsAsync("TEST11", default) is { Answered: true, Value.Expirations.Count: 0 });
        Assert.True(await none.OptionChainAsync("TEST11", Expiration, null, default) is { Answered: true, Value.Series.Count: 0 });
        Assert.True(await none.OptionAnalyticsAsync("TEST11", Expiration, null, default) is { Answered: true, Value.Analytics.Count: 0 });
        Assert.True(await none.IvRankAsync("TEST11", default) is { Answered: true, Value.Count: 0 });
        var refused = Answering("{}", HttpStatusCode.BadRequest);
        Assert.False((await refused.OptionExpirationsAsync("TEST11", default)).Answered);
        Assert.False((await refused.TermStructureAsync("DI1", default)).Answered);
    }

    [Fact]
    public async Task TheCurveHasTheRateOnlyInInterestContracts()
    {
        var index = (await Answering(Recorded("futures-term-structure.WIN")).TermStructureAsync("WIN", default)).Value!;
        Assert.Equal(("WIN", 13), (index.Asset, index.Contracts!.Count));
        Assert.True(index.Contracts[0] is { Symbol: "WING27", QuotationType: "price", ExpirationDate: "2027-02-17", Settlement: 170514, SettlementRate: null, Date: 1798588800 });

        var rates = (await Answering("""{"asset":"DI1","contracts":[{"symbol":"DI1F28","quotationType":"rate","expirationDate":"2028-01-03","date":1798588800,"settlement":88000.5,"settlementRate":13.25}]}""")
            .TermStructureAsync("DI1", default)).Value!;
        Assert.True(Assert.Single(rates.Contracts!) is { Symbol: "DI1F28", QuotationType: "rate", SettlementRate: 13.25 });
        Assert.Equal(["/api/v2/futures/term-structure?asset=WIN", "/api/v2/futures/term-structure?asset=DI1"], _asked);
    }

    [Fact]
    public async Task AllOfThemAreDetailAndStopFirstWhenTheMonthIsNearItsEnd()
    {
        _repo.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(45_000, 500_000, DateTimeOffset.UtcNow) };
        var client = Answering("{}");
        Assert.Equal(["TEST3"], (await client.NewsAsync(["TEST3"], null, null, default)).Failed);
        Assert.Equal(BrapiOutcome.NotSent, (await client.MarketNewsAsync(null, null, default)).Outcome);
        Assert.Equal(["TEST3"], (await client.EarningsCalendarAsync(["TEST3"], From, To, default)).Failed);
        Assert.Equal(["TEST3"], (await client.InsiderTransactionsAsync(["TEST3"], From, To, 1, default)).Failed);
        Assert.Equal(["TEST3"], (await client.ShareholdersAsync(["TEST3"], default)).Failed);
        Assert.Equal(BrapiOutcome.NotSent, (await client.OptionExpirationsAsync("TEST3", default)).Outcome);
        Assert.Equal(BrapiOutcome.NotSent, (await client.OptionChainAsync("TEST3", Expiration, null, default)).Outcome);
        Assert.Equal(BrapiOutcome.NotSent, (await client.OptionAnalyticsAsync("TEST3", Expiration, null, default)).Outcome);
        Assert.Equal(BrapiOutcome.NotSent, (await client.IvRankAsync("TEST3", default)).Outcome);
        Assert.Equal(BrapiOutcome.NotSent, (await client.TermStructureAsync("DI1", default)).Outcome);
        Assert.Empty(_asked);
    }
}
