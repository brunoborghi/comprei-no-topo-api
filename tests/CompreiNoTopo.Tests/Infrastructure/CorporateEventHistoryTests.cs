using System.Net;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class CorporateEventHistoryTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private static string Day(int daysAgo) => Today.AddDays(-daysAgo).ToString("yyyy-MM-dd");

    private static ServerCorporateEvent Cash(string source, int daysAgo, double amount, string? pay = null) =>
        new($"{source}-{daysAgo}", "ABCD3", "dividend", Day(daysAgo), pay, amount, null, null, null, "BRL", source, "Dividendo");

    private static ServerCorporateEvent Split(int daysAgo, double numerator = 3) =>
        new($"split-{daysAgo}", "ABCD3", "split", Day(daysAgo), null, null, numerator, 1, $"{numerator}:1", "BRL", "yahoo", "Desdobramento");

    /// Answers the market feed with one dividend and one split, or fails it. Every other host fails.
    private sealed class Feed : HttpMessageHandler
    {
        public bool Up { get; set; } = true;
        public List<string> Ranges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host.Contains("brapi", StringComparison.Ordinal))
                throw new HttpRequestException("Request headers must contain only ASCII characters.");
            if (!request.RequestUri.Host.Contains("yahoo", StringComparison.Ordinal) || !Up)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            Ranges.Add(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["range"]!);
            long Unix(int daysAgo) => new DateTimeOffset(Today.AddDays(-daysAgo).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();
            var json = "{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\"},\"events\":{" +
                "\"dividends\":{\"a\":{\"amount\":1.5,\"date\":" + Unix(400) + "}}," +
                "\"splits\":{\"b\":{\"date\":" + Unix(2000) + ",\"numerator\":3,\"denominator\":1,\"splitRatio\":\"3:1\"}}}}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private static (MarketProxyService Market, InMemorySharedMarketRepository Repo, Feed Feed) Service()
    {
        var feed = new Feed();
        var repo = new InMemorySharedMarketRepository();
        return (new MarketProxyService(new StubHttpClientFactory(feed), new MemoryCache(new MemoryCacheOptions()), repo), repo, feed);
    }

    [Theory]
    [InlineData("abc123", "abc123")]
    [InlineData("  abc123\r\n", "abc123")]
    [InlineData("\uFEFFabc123", "abc123")]
    [InlineData("abc\u2026123", null)]
    [InlineData("abc 123", null)]
    [InlineData("MY_BRAPI_TOKEN", null)]
    [InlineData("", null)]
    public void TokenThatCannotGoInAHeaderIsRefused(string raw, string? expected) =>
        Assert.Equal(expected, MarketProxyService.NormalizeBrapiToken(raw));

    [Fact]
    public void ASourceReplacesOnlyItsOwnWindow()
    {
        ServerCorporateEvent[] stored = [Split(2000), Split(1000, 2), Cash("yahoo", 3000, 1), Cash("yahoo", 900, 2), Cash("b3", 200, 3, Day(190)), Cash("ri", 500, 4, Day(490))];

        // Only the exchange answered: nothing the feed knew is lost.
        var partial = MarketProxyService.MergeCollectedHistory("ABCD3", stored, [Cash("b3", 100, 5, Day(90))], feedFrom: null);
        Assert.Equal(2, partial.Count(e => e.Kind == "split"));
        Assert.Equal(new[] { 1d, 2d, 4d, 3d, 5d }, partial.Where(e => e.Kind == "dividend").Select(e => e.AmountPerShare!.Value));

        // The feed answered for the last five years: its older event stays, the rest is replaced.
        var refreshed = MarketProxyService.MergeCollectedHistory("ABCD3", stored, [Cash("yahoo", 800, 6)], Today.AddYears(-5));
        Assert.Equal(Day(2000), Assert.Single(refreshed, e => e.Kind == "split").ExDate);
        Assert.Equal(new[] { 1d, 6d, 4d, 3d }, refreshed.Where(e => e.Kind == "dividend").Select(e => e.AmountPerShare!.Value));
    }

    [Fact]
    public void TheSameQuantityEventCountsOnce()
    {
        var events = MarketProxyService.CanonicalizeServerEvents("ABCD3", [Split(2000), Split(2000) with { Id = "again" }, Split(900, 2)]);
        Assert.Equal(2, events.Count);
        Assert.Single(MarketProxyService.MergeCollectedHistory("ABCD3", [Split(2000)], [Split(2000) with { Id = "again" }], Today.AddYears(-10)));
    }

    [Fact]
    public async Task TheFeedAnswerSurvivesAnotherSourceFailingAndRecordsTheRange()
    {
        var (market, repo, feed) = Service();

        var batch = await market.GetCorporateEventsCoverageAsync(["ABCD3"], CancellationToken.None);

        Assert.Equal(new[] { "split", "dividend" }, batch.Events["ABCD3"].Select(e => e.Kind));
        Assert.Empty(batch.Failed);
        Assert.Equal(Today.AddYears(-10), batch.CoveredFrom["ABCD3"]);
        Assert.Equal(Today.AddYears(-10).ToString("yyyy-MM-dd"), repo.Peek("ABCD3")!.CoveredFrom);
        Assert.Equal(new[] { "10y" }, feed.Ranges);

        // A reader of one year gets its slice and neither narrows the history nor asks again.
        var year = await market.GetCorporateEventsAsync("ABCD3", "1y", CancellationToken.None);
        Assert.Empty(year);
        Assert.Equal(2, repo.Peek("ABCD3")!.Events.Count);
        Assert.Single(feed.Ranges);
    }

    [Fact]
    public async Task AReaderOfOneYearStillCollectsTheWholeRange()
    {
        var (market, repo, feed) = Service();
        Assert.Empty(await market.GetCorporateEventsAsync("ABCD3", "1y", CancellationToken.None));
        Assert.Equal(new[] { "10y" }, feed.Ranges);
        Assert.Equal(2, repo.Peek("ABCD3")!.Events.Count);
    }

    [Fact]
    public async Task AFailedFeedKeepsTheStoredHistoryAndReportsTheTicker()
    {
        var (market, repo, feed) = Service();
        feed.Up = false;
        // A partial document from before the range was recorded, fresh enough to have been trusted.
        repo.Seed(new CorporateEventsCacheDocument("ABCD3", [Split(2000), Cash("b3", 200, 3, Day(190))],
            DateTimeOffset.UtcNow.ToString("O"), null, null, null));

        var batch = await market.GetCorporateEventsCoverageAsync(["ABCD3", "WXYZ3"], CancellationToken.None);

        Assert.Equal(2, batch.Events["ABCD3"].Count);
        Assert.Equal(new[] { "ABCD3", "WXYZ3" }, batch.Failed.Order());
        Assert.Empty(batch.CoveredFrom);
        Assert.Equal(2, repo.Peek("ABCD3")!.Events.Count);
        Assert.Null(repo.Peek("ABCD3")!.CoveredFrom);
        Assert.Null(repo.Peek("WXYZ3"));

        // The failure is not remembered as an empty history: once the feed is back it is read.
        market.InvalidateCorporateEventsMemoryCache("ABCD3");
        feed.Up = true;
        var recovered = await market.GetCorporateEventsCoverageAsync(["ABCD3"], CancellationToken.None);
        Assert.Empty(recovered.Failed);
        Assert.Equal(3, recovered.Events["ABCD3"].Count);
        Assert.Single(recovered.Events["ABCD3"], e => e.Kind == "split");
    }
}
