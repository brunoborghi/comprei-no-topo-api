using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The news of the main source and the order of the sources in the third version of the feed. The answers are synthetic, but for the two
// recorded with the key, in which every text of the publishers is only its length and every ticker but the public test one is TEST3.
public sealed class BrapiNewsReaderTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1000 });
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly Clock _clock = new();
    private readonly Net _net = new();
    private string? _key = "test-key";
    private string _daily = "100";

    public void Dispose() => _cache.Dispose();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Func<string, (HttpStatusCode Status, string Body)> News { get; set; } = _ => (HttpStatusCode.OK, """{"results":[]}""");
        public bool Hangs { get; set; }
        public bool FeedDown { get; set; }
        public string Feed { get; set; } = """
            {"news":[{"title":"Same story","publisher":"Paper","link":"https://example.org/a?utm_source=x","providerPublishTime":1798632000},
            {"title":"Another","publisher":"Paper","link":"https://example.org/z","providerPublishTime":1798628400}]}
            """;
        /// The requests the provider counts.
        public string[] Asked { get { lock (_asked) return [.. _asked.Order(StringComparer.Ordinal)]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = (HttpStatusCode.OK, "<rss><channel></channel></rss>");
            if (request.RequestUri!.Host == "brapi.dev")
            {
                lock (_asked) _asked.Add(request.RequestUri.PathAndQuery["/api/v2/".Length..]);
                if (Hangs) await Task.Delay(Timeout.Infinite, ct);
                (status, body) = News(request.RequestUri.PathAndQuery);
            }
            else if (FeedDown) status = HttpStatusCode.ServiceUnavailable;
            else if (request.RequestUri.Host.Contains("yahoo", StringComparison.Ordinal)) body = Feed;
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private BrapiNewsReader Reader(TimeSpan? limit = null)
    {
        var http = new StubHttpClientFactory(_net);
        var client = new BrapiClient(http, new(_cache, _repo, () => _daily), () => _key);
        return new(client, new(client, _repo, clock: _clock), _cache, clock: _clock) { Limit = limit ?? TimeSpan.FromSeconds(5) };
    }

    private NewsAndLogoService Service(BrapiNewsReader? reader = null) => new(new StubHttpClientFactory(_net), _cache, null, reader ?? Reader());

    private static NewsQuery Query(string[] tickers, int version = 3, int? least = null, string[]? types = null, DateOnly? from = null, DateOnly? to = null) =>
        new(tickers, from, to, version, least, types ?? [], 1, 100);

    private static string[] Coverage(NewsPage page, string list) =>
        [.. JsonSerializer.SerializeToElement(page.Coverage).GetProperty(list).EnumerateArray().Select(s => s.GetString()!)];

    private static string Story(string id, int importance = 4, string type = "earnings", string at = "2026-12-30T12:00:00Z", string url = "https://example.org/a") => $$"""
        {"id":"{{id}}","title":"Story {{id}}","summary":"Two lines.","keyPoints":["One"," ","Two"],"article":"THE WHOLE ARTICLE","eventType":"{{type}}",
        "sentiment":{"label":"mixed","score":-0.2},"importance":{{importance}},
        "assets":[{"ticker":"TEST4","tickers":["TEST3","TEST4"],"name":"Synthetic","type":"stock","relevance":"primary"}],
        "sources":[{"name":"Paper","title":"T","url":"{{url}}","publishedAt":"2026-12-30T11:00:00Z"},{"name":"Other","title":"T","url":"https://example.org/b#x","publishedAt":null}],
        "publishedAt":"{{at}}","updatedAt":"2026-12-30T14:00:00Z"}
        """;

    private void Answers(params string[] stories) => _net.News = _ => (HttpStatusCode.OK, $$"""{"results":[{{string.Join(',', stories)}}]}""");

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    /// The identifiers were recorded as their length, all the same. Here each is its place in the list.
    private void AnswerRecorded(string name)
    {
        var root = JsonNode.Parse(Recorded(name))!;
        foreach (var (story, i) in root["results"]!.AsArray().Select((s, i) => (s!, i))) story["id"] = $"n{i}";
        var body = root.ToJsonString();
        _net.News = _ => (HttpStatusCode.OK, body);
    }

    [Fact]
    public async Task TheRecordedNewsOfACompanyAreAllRead()
    {
        AnswerRecorded("news.PETR4");
        var read = await Reader().ReadAsync(["PETR4"], null, null, default);
        Assert.True(read is { Complete: true, Items.Count: 50 });
        Assert.All(read.Items, n =>
        {
            Assert.True(n is { Source: "brapi", Category: "Carteira", Generated: true, Importance: >= 2 and <= 5, EventType: not null, Sentiment.Score: >= -0.4 and <= 0.6 });
            Assert.True(n is { Title.Length: > 0, Publisher.Length: > 0, CanonicalUrl: not null, PublishedAt: not null, Summary: not null, KeyPoints.Count: > 0, Sources.Count: > 0 });
            Assert.Contains("PETR4", n.RelatedTickers);
        });
        var first = read.Items[0];
        // The hour is of the provider, in UTC. PETR3 is the code of the company in the story, and PETR4 is the one asked for.
        Assert.Equal(("earnings", "mixed", -0.1, 3, "2026-12-31T12:56:43.0000000+00:00"),
            (first.EventType, first.Sentiment!.Label, first.Sentiment.Score, first.Importance, first.PublishedAt));
        Assert.Equal(["PETR3", "PETR4", "TEST3"], first.RelatedTickers);
        Assert.Equal(12, read.Items.Count(n => n.EventType == "operations"));
        Assert.Equal(10, read.Items.Max(n => n.Sources!.Count));
    }

    [Fact]
    public async Task TheRecordedNewsOfTheMarketMayNameNoCompany()
    {
        AnswerRecorded("news-market");
        var read = await Reader().ReadAsync([], null, null, default);
        Assert.True(read is { Complete: true, Items.Count: 50 });
        Assert.Equal(20, read.Items.Count(n => n is { Category: "Macro", EventType: "macro" }));
        Assert.Equal(30, read.Items.Count(n => n.Category == "Brasil / B3"));
        Assert.Contains(read.Items, n => n.RelatedTickers.Count == 0);
        Assert.All(read.Items, n => Assert.True(n is { EventType: not null, Importance: >= 2 and <= 4, Sentiment: not null, PublishedAt: not null, CanonicalUrl: not null }));
    }

    [Fact]
    public async Task AStoryTheFeedAlsoHasIsOneItemWithTheSourcesItCites()
    {
        Answers(Story("n1"));
        var page = await Service().ReadNewsAsync(Query(["TEST3"]), default);

        Assert.Equal(["brapi", "yahoo"], page.Items.Select(n => n.Source));
        Assert.Equal("Another", page.Items[1].Title);
        var story = page.Items[0];
        Assert.True(story is
        {
            Title: "Story n1",
            Publisher: "Paper",
            CanonicalUrl: "https://example.org/a",
            Category: "Carteira",
            EventType: "earnings",
            Importance: 4,
            Summary: "Two lines.",
            Generated: true,
            Sentiment: { Label: "mixed", Score: -0.2 },
            PublishedAt: "2026-12-30T12:00:00.0000000+00:00"
        });
        // The class asked for is there even when the story names the other one.
        Assert.Equal(["TEST3", "TEST4"], story.RelatedTickers);
        Assert.Equal(["One", "Two"], story.KeyPoints!);
        Assert.Equal([new("Paper", "https://example.org/a", "2026-12-30T11:00:00.0000000+00:00"), new("Other", "https://example.org/b", null)], story.Sources!);
        Assert.Equal(_clock.Now, story.CollectedAt);
        Assert.Contains("brapi", Coverage(page, "successful"));
        Assert.Empty(Coverage(page, "unavailable"));
        Assert.DoesNotContain("WHOLE ARTICLE", JsonSerializer.Serialize(page), StringComparison.Ordinal);
        Assert.Equal(["news?tickers=TEST3&limit=50&includeArticle=false"], _net.Asked);
    }

    [Fact]
    public async Task TheFiltersKeepOnlyWhatTheSourceSaidOfTheStory()
    {
        Answers(Story("n3", 3), Story("n4", 4, "dividends"), Story("n5", 5));
        var service = Service();
        Assert.Equal(["Story n4", "Story n5"], (await service.ReadNewsAsync(Query(["TEST3"], least: 4), default)).Items.Select(n => n.Title).Order());
        Assert.Equal("Story n4", Assert.Single((await service.ReadNewsAsync(Query(["TEST3"], types: ["dividends"]), default)).Items).Title);
        // The filter is of this side: the answer kept serves them all.
        Assert.Single(_net.Asked);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("form")]
    [InlineData("hangs")]
    [InlineData("quota")]
    [InlineData("key")]
    public async Task WithoutTheMainSourceTheFeedAnswersAndTheCoverageSaysSo(string why)
    {
        if (why == "refused") _net.News = _ => (HttpStatusCode.BadGateway, "");
        if (why == "form") _net.News = _ => (HttpStatusCode.OK, """{"results":{"id":7}}""");
        if (why == "quota") _daily = "0";
        if (why == "key") _key = null;
        _net.Hangs = why == "hangs";
        var service = Service(Reader(TimeSpan.FromMilliseconds(why == "hangs" ? 200 : 5000)));
        var page = await service.ReadNewsAsync(Query(["TEST3"]), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["Same story", "Another"], page.Items.Select(n => n.Title));
        Assert.Equal(["brapi"], Coverage(page, "unavailable"));
        Assert.DoesNotContain("brapi", Coverage(page, "successful"));

        // It is not asked again at once.
        var asked = _net.Asked.Length;
        Assert.Equal(why is "quota" or "key" ? 0 : 1, asked);
        await service.ReadNewsAsync(Query(["TEST3"]), default);
        Assert.Equal(asked, _net.Asked.Length);
        if (why != "refused") return;
        Answers(Story("n1"));
        _clock.Now += TimeSpan.FromMinutes(6);
        Assert.Empty(Coverage(await service.ReadNewsAsync(Query(["TEST3"]), default), "unavailable"));
    }

    [Fact]
    public async Task TheMainSourceAloneIsStillAnAnswer()
    {
        _net.FeedDown = true;
        Answers(Story("n1"));
        var page = await Service().ReadNewsAsync(Query(["TEST3"]), default);
        Assert.Equal("brapi", Assert.Single(page.Items).Source);
        Assert.Equal("partial", JsonSerializer.SerializeToElement(page.Coverage).GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheOlderVersionsDoNotChangeAndDoNotAskTheMainSource()
    {
        Answers(Story("n1"));
        foreach (var version in new[] { 1, 2 })
        {
            var page = await Service().ReadNewsAsync(Query(["TEST3"], version), default);
            Assert.Equal(["Same story", "Another"], page.Items.Select(n => n.Title));
            Assert.All(page.Items, n => Assert.True(n is { Source: "yahoo", EventType: null, Generated: null }));
            Assert.DoesNotContain("brapi", Coverage(page, "unavailable"));
        }
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task WhatTheStoryLeavesOutIsAbsentAndWhatCannotBeReadDoesNotPass()
    {
        Answers("null", """{"id":"n0","title":" "}""", """{"title":"Bare"}""", """
            {"id":"n2","title":"Odd","summary":" ","keyPoints":[null],"eventType":"unheard","importance":9,"sentiment":{"label":"angry","score":3},
            "assets":[null,{"ticker":null,"tickers":null},{"ticker":"../x"}],"publishedAt":"soon",
            "sources":[null,{"name":null,"url":"javascript:alert(1)"},{"name":"No address","url":"ftp://example.org"},{"name":null,"url":"https://www.example.org/c","publishedAt":"bad"}]}
            """, """{"id":"n3","title":"Rates","eventType":"Macro","publishedAt":"2026-12-29T09:00:00-03:00"}""");
        var read = await Reader().ReadAsync([], null, null, default);

        Assert.Equal(["Bare", "Odd", "Rates"], read.Items.Select(n => n.Title));
        Assert.Equal(3, read.Items.Select(n => n.Id).Distinct().Count());
        Assert.True(read.Items[0] is
        { Publisher: "BRAPI", Link: null, PublishedAt: null, EventType: null, Sentiment: null, Importance: null, Summary: null, KeyPoints: null, Sources: null, Generated: true, RelatedTickers.Count: 0 });
        // The publisher and the address are of the same source, the first one with an address.
        Assert.True(read.Items[1] is
        { Publisher: "www.example.org", Link: "https://www.example.org/c", PublishedAt: null, EventType: null, Sentiment: null, Importance: null, Summary: null, KeyPoints: null, RelatedTickers.Count: 0, Category: "Brasil / B3" });
        Assert.Equal([new("No address", null, null), new("www.example.org", "https://www.example.org/c", null)], read.Items[1].Sources!);
        Assert.True(read.Items[2] is { EventType: "macro", Category: "Macro", PublishedAt: "2026-12-29T12:00:00.0000000+00:00" });
    }

    [Fact]
    public async Task OnlyTickersOfB3AreAskedInBatchesKeptForHalfAnHour()
    {
        var many = Enumerable.Range(0, 21).Select(i => $"T{i:000}3").ToArray();
        // The second batch fails, and what the first brought is not lost.
        _net.News = path => path.Contains("T0203", StringComparison.Ordinal) ? (HttpStatusCode.BadGateway, "") : (HttpStatusCode.OK, $$"""{"results":[{{Story("n1")}}]}""");
        var reader = Reader();
        var read = await reader.ReadAsync([.. many, "AAPL", "BRK-B"], null, null, default);
        Assert.True(read is { Items.Count: 1, Answered: true, Complete: false, Cached: false });
        Assert.Equal(2, _net.Asked.Length);
        Assert.DoesNotContain(_net.Asked, path => path.Contains("AAPL", StringComparison.Ordinal) || path.Contains("BRK", StringComparison.Ordinal));
        var page = await Service(reader).ReadNewsAsync(Query(many), default);
        Assert.Contains("brapi", Coverage(page, "successful"));
        Assert.Equal(["brapi"], Coverage(page, "unavailable"));

        _clock.Now += TimeSpan.FromMinutes(29);
        Answers(Story("n1"), Story("n2"));
        Assert.True(await reader.ReadAsync(many, null, null, default) is { Items.Count: 2, Complete: true });
        Assert.Equal(3, _net.Asked.Length);
        Assert.True((await reader.ReadAsync(many, null, null, default)).Cached);
        _clock.Now += TimeSpan.FromMinutes(2);
        await reader.ReadAsync(many, null, null, default);
        Assert.Equal(4, _net.Asked.Length);
    }

    [Fact]
    public async Task WithoutATickerOfB3TheMarketIsAskedOnceByWhoeverComesTogether()
    {
        Answers(Story("n1"));
        var reader = Reader();
        await Task.WhenAll(reader.ReadAsync([], null, null, default), reader.ReadAsync(["AAPL"], null, null, default), reader.ReadAsync([], null, null, default));
        Assert.Equal(["news/market?limit=50&includeArticle=false"], _net.Asked);
    }

    /// The days of the provider are of Brasília and the ones of the feed are UTC, which begin the evening before.
    [Fact]
    public async Task ThePeriodAskedIsTheOneOfTheFeed()
    {
        _net.Feed = """{"news":[]}""";
        Answers(Story("in", at: "2026-12-01T00:30:00Z"), Story("before", at: "2026-11-30T23:30:00Z"), Story("after", at: "2026-12-03T01:00:00Z"));
        var page = await Service().ReadNewsAsync(Query(["TEST3"], from: new(2026, 12, 1), to: new(2026, 12, 2)), default);
        Assert.Equal("Story in", Assert.Single(page.Items).Title);
        Assert.Equal(["news?tickers=TEST3&from=2026-11-30&to=2026-12-02&limit=50&includeArticle=false"], _net.Asked);
        await Service().ReadNewsAsync(Query([], from: DateOnly.MinValue), default);
    }

    /// The probe records the real answer in a public repository.
    [Fact]
    public void TheRecordedAnswerKeepsTheFormAndLosesTheText()
    {
        var kept = Integration.NewsRecording.WithoutText($$"""{"results":[{{Story("secret-id")}},{"title":"Untold","topics":["Untold"],"assets":[{"ticker":"PETR4","tickers":["PETR3","VALE3"]}],"image":{"url":"https://example.org/untold.png"},"other":{"deep":"Untold"},"importance":null}],"nextCursor":"Untold"}""");
        foreach (var gone in new[] { "Untold", "untold", "secret-id", "THE WHOLE ARTICLE", "Two lines.", "Paper", "VALE3", "Synthetic", "/a\"" })
            Assert.DoesNotContain(gone, kept, StringComparison.Ordinal);
        var rows = JsonSerializer.Deserialize<JsonElement>(kept).GetProperty("results");
        Assert.Equal(("earnings", 4, "2026-12-30T12:00:00Z"), (rows[0].GetProperty("eventType").GetString(), rows[0].GetProperty("importance").GetInt32(), rows[0].GetProperty("publishedAt").GetString()));
        Assert.StartsWith("https://example.org/", rows[0].GetProperty("sources")[0].GetProperty("url").GetString());
        Assert.Equal(["PETR3", "TEST3"], rows[1].GetProperty("assets")[0].GetProperty("tickers").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("importance").ValueKind);
    }

    [Fact]
    public async Task OnlyTheCallerWhoLeavesStopsTheReading()
    {
        _net.Hangs = true;
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().ReadNewsAsync(Query(["TEST3"]), caller.Token));
    }
}
