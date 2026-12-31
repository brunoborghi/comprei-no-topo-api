using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The contract of the readings of news, ownership and options: what is refused, what reaches the reader and the form
// of each answer. What fills them has tests of its own. The alerts route is in AccessTests, with the identity of its job.
public sealed class FollowUpReadingsHttpTests
{
    private const string At = "2026-12-30T12:00:00.0000000Z";

    /// Answers the two feeds the news have today, and counts what is asked of brapi.
    private sealed class Upstream : HttpMessageHandler
    {
        public int Total;
        public int Brapi;
        /// What the main source of the news answers. Without it the source is down.
        public string? News;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Total);
            var host = request.RequestUri!.Host;
            if (host == "brapi.dev")
            {
                Interlocked.Increment(ref Brapi);
                return Task.FromResult(News is null ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(News, Encoding.UTF8, "application/json") });
            }
            var body = host.Contains("google", StringComparison.Ordinal)
                ? "<rss><channel><language>pt-BR</language><item><title>Synthetic without a link</title></item></channel></rss>"
                : host.Contains("yahoo", StringComparison.Ordinal) ? """{"news":[{"title":"Synthetic","link":"https://example.org/a"}]}""" : null;
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    /// With a key, so that a request to the provider would leave.
    private static WebApplicationFactory<Program> Host(Action<IServiceCollection>? configure = null, Upstream? upstream = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => "test-key"));
                configure?.Invoke(services);
                var handler = upstream ?? new Upstream();
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => handler));
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        return client;
    }

    private static async Task<JsonElement> Body(HttpClient client, string route, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var response = await client.GetAsync(route);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static void Form(JsonElement item, params string[] fields) =>
        Assert.Equal(fields.Order(StringComparer.Ordinal), item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    /// Each route has a test of its own that calls this. Whoever fills the route removes that test, and only that one.
    private static async Task NotFilledYet(string route)
    {
        var upstream = new Upstream();
        using var host = Host(upstream: upstream);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        using var client = Client(host);
        var body = await Body(client, route, HttpStatusCode.NotFound);
        Form(body, "reason", "error");
        Assert.Equal("not_available", body.GetProperty("reason").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.Equal(0, upstream.Total);
    }

    [Fact]
    public Task OwnershipIsNotFilledYet() => NotFilledYet("/api/v1/market/ownership/TEST3");

    [Fact]
    public Task OptionsAreNotFilledYet() => NotFilledYet("/api/v1/market/options/TEST3");

    [Fact]
    public Task TheChainIsNotFilledYet() => NotFilledYet("/api/v1/market/options/TEST3/chain?expiration=2027-01-15");

    private sealed class Readers : IOwnershipReader, IOptionsReader
    {
        public List<string> Asked { get; } = [];
        public string? Refusal { get; init; }

        Task<SourceReading<OwnershipReading>> IOwnershipReader.ReadAsync(string ticker, CancellationToken ct)
        {
            Asked.Add(ticker);
            return Task.FromResult(Refusal is { } reason ? new SourceReading<OwnershipReading>(reason) : new OwnershipReading(ticker, "Synthetic", "brapi", At, [],
                new("2026-11-01", [new("2026-11", "director", "credit", 500, null)]),
                new("2026-12-31", 61.2, [new("Synthetic", "company", true, 29, 50.2, null)], new(10, 2, null))));
        }

        Task<SourceReading<OptionsReading>> IOptionsReader.ReadAsync(string ticker, CancellationToken ct)
        {
            Asked.Add(ticker);
            return Task.FromResult<SourceReading<OptionsReading>>(new OptionsReading(ticker, "2026-12-29", 42.1, "brapi", At, [ReadingReasons.NoOptions], [],
                new("2026-12-29", 27.4, 26.7, 10.6, 247)));
        }

        Task<SourceReading<OptionChainReading>> IOptionsReader.ReadChainAsync(string ticker, DateOnly expiration, string? side, CancellationToken ct)
        {
            Asked.Add($"{ticker} {expiration:yyyy-MM-dd} {side}");
            return Task.FromResult<SourceReading<OptionChainReading>>(new OptionChainReading(ticker, "2027-01-15", "2026-12-29", 42.1, "brapi", At, [],
                [new("TESTA20", "call", "european", 20, 1.5, null, null, 3, 100, 500, null, null, null, null, null)]));
        }
    }

    private static WebApplicationFactory<Program> Filled(Readers readers) => Host(services =>
    {
        services.AddSingleton<IOwnershipReader>(readers);
        services.AddSingleton<IOptionsReader>(readers);
    });

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task OwnershipAndOptionsKeepTheFormOfTheContract(string prefix)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        var owners = await Body(client, prefix + "/ownership/test3.SA");
        Form(owners, "ticker", "companyName", "source", "fetchedAt", "reasons", "insiders", "shareholders");
        Form(owners.GetProperty("insiders"), "latestReportDate", "months");
        var month = owners.GetProperty("insiders").GetProperty("months")[0];
        Form(month, "month", "roleGroup", "direction", "quantity", "volumeBrl");
        // What the source left out is null in the answer, never zero.
        Assert.Equal(JsonValueKind.Null, month.GetProperty("volumeBrl").ValueKind);
        var holders = owners.GetProperty("shareholders");
        Form(holders, "referenceDate", "freeFloatPct", "holders", "holderCounts");
        Form(holders.GetProperty("holders")[0], "name", "kind", "isController", "totalPct", "commonPct", "preferredPct");
        Form(holders.GetProperty("holderCounts"), "individuals", "companies", "institutions");

        var options = await Body(client, prefix + "/options/TEST3");
        Form(options, "ticker", "referenceDate", "underlyingPrice", "source", "fetchedAt", "reasons", "expirations", "ivRank");
        Form(options.GetProperty("ivRank"), "date", "ivPct", "ivRank", "ivPercentile", "windowDays");
        Assert.Equal("no_options", options.GetProperty("reasons")[0].GetString());

        var chain = await Body(client, prefix + "/options/TEST3/chain?expiration=2027-01-15&side=Call");
        Form(chain, "ticker", "expiration", "referenceDate", "underlyingPrice", "source", "fetchedAt", "reasons", "series");
        Form(chain.GetProperty("series")[0], "symbol", "side", "style", "strike", "close", "bid", "ask", "trades", "volume", "openInterest",
            "impliedVolatilityPct", "delta", "gamma", "theta", "vega");
        Assert.Equal(JsonValueKind.Null, chain.GetProperty("series")[0].GetProperty("impliedVolatilityPct").ValueKind);
        await Body(client, prefix + "/options/TEST3/chain?expiration=2027-01-15");
        Assert.Equal(["TEST3", "TEST3", "TEST3 2027-01-15 call", "TEST3 2027-01-15 "], readers.Asked);
    }

    [Theory]
    [InlineData("ownership/3")]
    [InlineData("ownership/BRK-B")]
    [InlineData("options/3")]
    [InlineData("options/3/chain?expiration=2027-01-15")]
    [InlineData("options/TEST3/chain")]
    [InlineData("options/TEST3/chain?expiration=15-01-2027")]
    [InlineData("options/TEST3/chain?expiration=2027-02-30")]
    [InlineData("options/TEST3/chain?expiration=2027-01-15&side=both")]
    public async Task ARequestThatCannotBeReadIsRefusedBeforeTheReader(string route)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        Assert.False(string.IsNullOrWhiteSpace((await Body(client, "/api/v1/market/" + route, HttpStatusCode.BadRequest)).GetProperty("error").GetString()));
        Assert.Empty(readers.Asked);
    }

    [Fact]
    public async Task TheReaderSaysWhyAClassHasNoOwners()
    {
        using var host = Filled(new Readers { Refusal = ReadingReasons.NotApplicable });
        using var client = Client(host);
        Assert.Equal("not_applicable", (await Body(client, "/api/v1/market/ownership/TEST11", HttpStatusCode.NotFound)).GetProperty("reason").GetString());
    }

    // News

    private sealed class Media : IMarketMedia
    {
        public List<NewsQuery> Asked { get; } = [];

        public Task<NewsPage> ReadNewsAsync(NewsQuery query, CancellationToken ct)
        {
            Asked.Add(query);
            var plain = new NewsItemDto("1", "Synthetic", "Paper", null, null, "Mercado", [], "rss");
            return Task.FromResult(new NewsPage([plain, plain with
            {
                Source = "brapi", EventType = "earnings", Sentiment = new("mixed", -0.2), Importance = 4, Summary = "Two lines.", KeyPoints = ["One"],
                Sources = [new("Paper", "https://example.org/a", At)], Generated = true
            }], 1, 20, 2, false, new { status = "partial" }, At));
        }

        public Task<LogoProxyResult> GetLogoAsync(string ticker, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly string[] OldNewsFields =
        ["id", "title", "publisher", "link", "publishedAt", "category", "relatedTickers", "source", "canonicalUrl", "language", "collectedAt"];

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task ANewsItemGainsFieldsOnlyWhenTheSourceHasThem(string prefix)
    {
        var media = new Media();
        using var host = Host(services => services.AddSingleton<IMarketMedia>(media));
        using var client = Client(host);
        var items = (await Body(client, prefix + "/news?feedVersion=3&minImportance=4&eventTypes=Earnings,%20dividends,earnings&tickers=TEST3&page=2&limit=10")).GetProperty("items");
        Form(items[0], OldNewsFields);
        Form(items[1], [.. OldNewsFields, "eventType", "sentiment", "importance", "summary", "keyPoints", "sources", "generated"]);
        Form(items[1].GetProperty("sentiment"), "label", "score");
        Form(items[1].GetProperty("sources")[0], "name", "url", "publishedAt");
        var query = Assert.Single(media.Asked);
        Assert.True(query is { FeedVersion: 3, MinImportance: 4, Page: 2, Limit: 10 });
        Assert.Equal(["earnings", "dividends"], query.EventTypes);
        Assert.Equal(["TEST3"], query.Tickers);
    }

    [Theory]
    [InlineData("minImportance=0", "minImportance")]
    [InlineData("minImportance=6", "minImportance")]
    [InlineData("eventTypes=earnings,unknown", "eventTypes")]
    public async Task ANewsFilterOutsideTheListIsRefusedOnlyInTheVersionThatHasIt(string filter, string parameter)
    {
        var media = new Media();
        using var host = Host(services => services.AddSingleton<IMarketMedia>(media));
        using var client = Client(host);
        var body = await Body(client, "/api/v1/market/news?feedVersion=3&" + filter, HttpStatusCode.BadRequest);
        Form(body, "error", "parameter", "accepted");
        Assert.Equal(parameter, body.GetProperty("parameter").GetString());
        Assert.NotEmpty(body.GetProperty("accepted").EnumerateArray());
        Assert.Empty(media.Asked);
        // The older versions never had the filters and go on ignoring them.
        await Body(client, "/api/v1/market/news?feedVersion=2&" + filter);
        await Body(client, "/api/v1/market/news?" + filter);
        Assert.All(media.Asked, q => Assert.True(q is { MinImportance: null, EventTypes.Count: 0 }));
    }

    [Fact]
    public async Task WithoutTheMainSourceTheThirdVersionAnswersTheCurrentFeedAndSaysSo()
    {
        var upstream = new Upstream();
        using var host = Host(upstream: upstream);
        using var client = Client(host);
        var third = await Body(client, "/api/v1/market/news?feedVersion=3");
        var second = await Body(client, "/api/v1/market/news?feedVersion=2");
        var first = await Body(client, "/api/v1/market/news");
        static string[] Unavailable(JsonElement page) => [.. page.GetProperty("coverage").GetProperty("unavailable").EnumerateArray().Select(s => s.GetString()!)];
        Assert.Equal(["brapi"], Unavailable(third));
        Assert.Empty(Unavailable(second));
        // The second version keeps the item without a link, and so does the third.
        Assert.Equal((2, 2, 1), (third.GetProperty("total").GetInt32(), second.GetProperty("total").GetInt32(), first.GetProperty("total").GetInt32()));
        Assert.All(second.GetProperty("items").EnumerateArray(), item => Form(item, OldNewsFields));
        Assert.All(third.GetProperty("items").EnumerateArray(), item => Form(item, OldNewsFields));
        // An item that says nothing of its importance or event does not pass the filter for them.
        Assert.Equal(0, (await Body(client, "/api/v1/market/news?feedVersion=3&minImportance=1")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Body(client, "/api/v1/market/news?feedVersion=3&eventTypes=other")).GetProperty("total").GetInt32());
        // Only the third version asks, and once: a source that is down is left alone for a while.
        Assert.Equal(1, upstream.Brapi);
    }

    [Fact]
    public async Task TheThirdVersionHasTheMainSourceAndCompletesItWithTheFeed()
    {
        var upstream = new Upstream
        {
            News = """
                {"results":[{"id":"n1","title":"Main","summary":"Two lines.","eventType":"earnings","importance":4,"sentiment":{"label":"mixed","score":0},
                "keyPoints":["One"],"sources":[{"name":"Paper","url":"https://example.org/a"}],"publishedAt":"2026-12-30T12:00:00Z"}]}
                """
        };
        using var host = Host(upstream: upstream);
        using var client = Client(host);
        var page = await Body(client, "/api/v1/market/news?feedVersion=3");
        var items = page.GetProperty("items").EnumerateArray().ToArray();
        // The story of the feed with the address the main source cites is gone; the one without an address stays.
        Assert.Equal(["Main", "Synthetic without a link"], items.Select(i => i.GetProperty("title").GetString()));
        Form(items[0], [.. OldNewsFields, "eventType", "sentiment", "importance", "summary", "keyPoints", "sources", "generated"]);
        Form(items[1], OldNewsFields);
        Assert.Empty(page.GetProperty("coverage").GetProperty("unavailable").EnumerateArray());
        Assert.Equal("Main", Assert.Single((await Body(client, "/api/v1/market/news?feedVersion=3&minImportance=4")).GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
    }

    // Fields added to answers that already exist

    [Fact]
    public void TheCalendarAndTheCurveGainFieldsWithoutChangingTheOldAnswer()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var item = new MarketCalendarItemDto("1", "2027-03-04", "Synthetic", "Resultados", "TEST3");
        string[] old = ["id", "date", "title", "category", "ticker", "revision", "source", "confirmation", "recordDate", "exDate", "paymentDate", "eventDate", "collectedAt"];
        Form(JsonSerializer.SerializeToElement(item, web), old);
        Form(JsonSerializer.SerializeToElement(item with { Status = "scheduled", FiscalPeriod = "FY2026", CallDate = "2027-03-05" }, web),
            [.. old, "status", "fiscalPeriod", "callDate"]);
        Form(JsonSerializer.SerializeToElement(item with { TradingStart = "2027-01-04", TradingEnd = "2027-01-15", PriceUnit = 12.5 }, web),
            [.. old, "tradingStart", "tradingEnd", "priceUnit"]);
        // A point of the curve without a real rate says null, and not zero.
        var point = JsonSerializer.SerializeToElement(new YieldCurvePoint(12, "DI1F28", 13.2, null, null), web);
        Form(point, "maturityMonths", "label", "preRatePct", "ipcaRealRatePct", "impliedInflationPct", "provenance");
        Assert.Equal(JsonValueKind.Null, point.GetProperty("ipcaRealRatePct").ValueKind);
    }

    [Fact]
    public async Task TheSenderHasNowhereToSendYet()
    {
        var upstream = new Upstream();
        using var host = Host(upstream: upstream);
        var result = await host.Services.GetRequiredService<IPushSender>().SendAsync(new("Synthetic", "Synthetic", "alert-1"), ["token"], default);
        Assert.Equal((0, 0, 0), (result.Sent, result.InvalidTokens.Count, upstream.Total));
    }
}
