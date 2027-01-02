using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Brapi as the first source of the income and of the quantity events of B3.
public sealed class BrapiDividendsTests : IDisposable
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly List<MemoryCache> _caches = [];
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private static string Day(int daysAgo) => Today.AddDays(-daysAgo).ToString("yyyy-MM-dd");
    private static string Instant(int daysAgo) => DateTimeOffset.UtcNow.AddDays(-daysAgo).ToString("O");
    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static JsonElement Recorded(string name, [CallerFilePath] string source = "") => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"))).RootElement;

    private static string Cash(string day, double raw, string? pay = null, string label = "DIVIDENDO", double? rate = null, string more = "") =>
        $"{{\"label\":\"{label}\",\"rate\":{Number(rate ?? raw)},\"rawRate\":{Number(raw)},\"lastDatePrior\":\"{day}T03:00:00.000Z\"," +
        $"\"paymentDate\":{(pay is null ? "null" : $"\"{pay}T03:00:00.000Z\"")}{more}}}";

    private static string Stock(string label, double factor, string complete, int lastDaysAgo) =>
        $"{{\"label\":\"{label}\",\"factor\":{Number(factor)},\"completeFactor\":\"{complete}\"," +
        $"\"lastDatePrior\":\"{Day(lastDaysAgo)}T03:00:00.000Z\",\"exDate\":\"{Day(lastDaysAgo - 1)}T03:00:00.000Z\"}}";

    private static string Data(string cash, string stock = "") => $"{{\"cashDividends\":[{cash}],\"stockDividends\":[{stock}],\"subscriptions\":[]}}";

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public Dictionary<string, string> Shares { get; } = [];
        public Dictionary<string, string> Funds { get; } = [];
        public Dictionary<string, string> Kinds { get; } = [];
        /// What the coverage says of a ticker, in place of its kind alone.
        public Dictionary<string, string> Coverage { get; } = [];
        public Func<Uri, bool> Down { get; set; } = _ => false;
        public string Feed { get; set; } = "{}";
        public bool FeedUp { get; set; } = true;
        public string? B3 { get; set; }

        /// Route and symbols of each request the provider counts.
        public string[] Counted
        {
            get
            {
                lock (_asked)
                    return [.. _asked.Where(u => u.Host == "brapi.dev" && !u.AbsolutePath.Contains("/tickers", StringComparison.Ordinal)).Select(u =>
                        u.AbsolutePath.Replace("/api/v2/", "", StringComparison.Ordinal) + "?" + Symbols(u)).Order(StringComparer.Ordinal)];
            }
        }
        public Uri[] All { get { lock (_asked) return [.. _asked]; } }

        private static string Symbols(Uri uri) => uri.Query.TrimStart('?').Split('&').Where(p => p.StartsWith("symbols=", StringComparison.Ordinal))
            .Select(p => p[8..]).FirstOrDefault() ?? "";

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri);
            return Task.FromResult(Answer(uri));
        }

        private HttpResponseMessage Answer(Uri uri)
        {
            if (Down(uri)) return new(HttpStatusCode.BadGateway);
            if (uri.Host.Contains("yahoo", StringComparison.Ordinal))
                return FeedUp ? Json("{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\"},\"events\":" + Feed + "}]}}") : new(HttpStatusCode.BadGateway);
            if (uri.Host != "brapi.dev") return B3 is null ? new(HttpStatusCode.ServiceUnavailable) : Json(B3);
            var symbols = Symbols(uri).Split(',');
            switch (uri.AbsolutePath)
            {
                case "/api/v2/tickers/coverage":
                    return Json("{\"results\":[" + string.Join(',', symbols.Where(Coverage.ContainsKey).Select(s =>
                        $"{{\"requestedSymbol\":\"{s}\",\"symbol\":\"{s}\",{Coverage[s]}}}").Concat(symbols.Where(Kinds.ContainsKey).Select(s =>
                        $"{{\"requestedSymbol\":\"{s}\",\"symbol\":\"{s}\",\"status\":\"available\",\"assetType\":\"x\",\"subType\":\"{Kinds[s]}\"}}"))) + "]}");
                case "/api/v2/stocks/dividends":
                    // The provider refuses the whole batch for one fund.
                    if (symbols.Any(Funds.ContainsKey)) return new(HttpStatusCode.BadRequest);
                    return Json("{\"results\":[" + string.Join(',', symbols.Where(Shares.ContainsKey).Select(s =>
                        $"{{\"requestedSymbol\":\"{s}\",\"symbol\":\"{s}\",\"changed\":false,\"data\":{Shares[s]}}}")) + "]}");
                case "/api/v2/fii/dividends":
                case "/api/v2/funds/dividends":
                    return Json("{\"dividends\":[" + string.Join(',', symbols.Where(Funds.ContainsKey).Select(s =>
                        "{\"symbol\":\"" + s + "\"," + Funds[s][1..])) +
                        "],\"pagination\":{\"page\":1,\"limit\":100,\"totalItems\":1,\"totalPages\":1,\"hasNextPage\":false}}");
                default:
                    return new(HttpStatusCode.NotFound);
            }
        }
    }

    /// Each call is a new process: only the repository is shared.
    private MarketProxyService Instance(Net net, InMemorySharedMarketRepository repo, string? setting = null, string budget = "50", string daily = "1000")
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => "test-key", brapiBudget: () => budget,
            brapiDailyBudget: () => daily, sources: new(() => setting));
    }

    private static async Task<InMemorySharedMarketRepository> Listed(params (string Symbol, string Kind)[] rows)
    {
        var repo = new InMemorySharedMarketRepository();
        if (rows.Length > 0)
            await repo.SaveSharedListAsync("tickers", new(DateTimeOffset.UtcNow, [JsonSerializer.Serialize(rows.Select(r =>
                new CatalogTicker(r.Symbol, r.Symbol, null, r.Kind, null, null, null, null, true, null, null, null, null)))]), default);
        return repo;
    }

    private static ServerCorporateEvent Event(string ticker, string source, string day, double amount, string? pay = null, string kind = "dividend", string? id = null) =>
        new(id ?? $"{source}-{day}-{Number(amount)}", ticker, kind, day, pay, amount, null, null, null, "BRL", source, "Provento");

    private static CorporateEventsCacheDocument Document(string ticker, string? chosen = null, int? restatement = MarketProxyService.RestatementRule,
        params ServerCorporateEvent[] events) =>
        new(ticker, events, Instant(0), chosen, null, null, CoveredFrom: Day(3700)) { Restatement = restatement };

    private OfficialDividendCacheSyncService Sync(Net net, InMemorySharedMarketRepository repo, MarketProxyService market)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(repo, new B3OfficialMarketDataService(new StubHttpClientFactory(net), cache), market);
    }

    // 1B.1 Routes

    [Fact]
    public async Task AMixedBatchBecomesOneRequestForEachRoute()
    {
        var net = new Net();
        foreach (var share in new[] { "PETR4", "VALE3" }) net.Shares[share] = Data(Cash(Day(30), 1, Day(20)));
        foreach (var fund in new[] { "MXRF11", "HGLG11", "TESA11", "TESB11" }) net.Funds[fund] = Cash(Day(30), 0.1, Day(20), "RENDIMENTO");
        var repo = await Listed(("PETR4", "stock"), ("VALE3", "stock"), ("MXRF11", "fii"), ("HGLG11", "fii"), ("TESA11", "fi-infra"), ("TESB11", "etf"));

        var batch = await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4", "MXRF11", "TESA11", "VALE3", "HGLG11", "TESB11"], default);

        Assert.Equal(["fii/dividends?MXRF11,HGLG11", "funds/dividends?TESA11,TESB11", "stocks/dividends?PETR4,VALE3"], net.Counted);
        Assert.Contains("includeRaw=true", net.All.Single(u => u.AbsolutePath.EndsWith("stocks/dividends", StringComparison.Ordinal)).Query);
        Assert.Equal(6, batch.Events.Count);
        Assert.All(batch.Events.Values, e => Assert.Equal("brapi", Assert.Single(e).Source));
        // The batch is the request of the day of every ticker in it, in this process and in the next one.
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4", "MXRF11"], default);
        await Instance(net, repo).GetCorporateEventsAsync("HGLG11", "1y", default, bypassCache: true);
        Assert.Equal(3, net.Counted.Length);
    }

    [Theory]
    [InlineData("fii", "fii/dividends")]
    [InlineData("etf", "funds/dividends")]
    [InlineData("fi-infra", "funds/dividends")]
    [InlineData("fi-agro", "funds/dividends")]
    [InlineData("fip", "funds/dividends")]
    [InlineData("fidc", "funds/dividends")]
    [InlineData("bdr", "stocks/dividends")]
    [InlineData("unit", "stocks/dividends")]
    public async Task ATickerOutsideTheStoredCatalogIsClassifiedByTheCoverage(string kind, string route)
    {
        var net = new Net { Kinds = { ["TESA11"] = kind } };
        await Instance(net, await Listed(("PETR4", "stock"))).GetCorporateEventsAsync("TESA11", "1y", default);
        Assert.Equal([$"{route}?TESA11"], net.Counted);
    }

    [Fact]
    public async Task WhatLooksLikeAFundAndNobodyClassifiedIsNotAskedAsAShare()
    {
        var net = new Net { Down = u => u.AbsolutePath.EndsWith("coverage", StringComparison.Ordinal) };
        net.Shares["PETR4"] = Data(Cash(Day(30), 1, Day(20)));
        var repo = await Listed();
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4", "HGLG11"], default);
        Assert.Equal(["stocks/dividends?PETR4"], net.Counted);
        // Nothing left for it, so nothing is recorded as a failure.
        Assert.Null(repo.Peek("HGLG11")?.Sources?.GetValueOrDefault("brapi"));
    }

    [Fact]
    public async Task TheFractionalTickerIsAskedByItsCanonicalCode()
    {
        var net = new Net();
        net.Shares["PETR4"] = Data(Cash(Day(30), 1, Day(20)));
        var events = await Instance(net, await Listed(("PETR4", "stock"))).GetCorporateEventsCoverageAsync(["PETR4F", "PETR4"], default);
        Assert.Equal(["stocks/dividends?PETR4"], net.Counted);
        Assert.Equal("PETR4F", Assert.Single(events.Events["PETR4F"]).Ticker);
        Assert.Equal("PETR4", Assert.Single(events.Events["PETR4"]).Ticker);
    }

    [Fact]
    public async Task ARouteThatFailsDoesNotTakeTheOthersWithIt()
    {
        var net = new Net { Down = u => u.AbsolutePath.EndsWith("fii/dividends", StringComparison.Ordinal) };
        net.Shares["PETR4"] = Data(Cash(Day(30), 1, Day(20)));
        net.Funds["MXRF11"] = Cash(Day(30), 0.1, Day(20), "RENDIMENTO");
        var repo = await Listed(("PETR4", "stock"), ("MXRF11", "fii"));
        repo.Seed(Document("MXRF11", events: Event("MXRF11", "b3", Day(60), 0.1, Day(50))));
        var batch = await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4", "MXRF11"], default);
        Assert.Equal("brapi", Assert.Single(batch.Events["PETR4"]).Source);
        Assert.Equal("b3", Assert.Single(batch.Events["MXRF11"]).Source);
        Assert.StartsWith(Day(0), repo.Peek("PETR4")!.Sources!["brapi"].AnsweredAt);
        Assert.StartsWith(Day(0), repo.Peek("MXRF11")!.Sources!["brapi"].FailedAt);
        Assert.Null(repo.Peek("MXRF11")!.Sources!["brapi"].AnsweredAt);
    }

    [Fact]
    public async Task WithoutRoomInTheBudgetNothingIsAskedNorRecorded()
    {
        var net = new Net();
        var repo = await Listed(("PETR4", "stock"));
        await Instance(net, repo, daily: "0").GetCorporateEventsCoverageAsync(["PETR4"], default);
        Assert.Empty(net.Counted);
        Assert.Null(repo.Peek("PETR4")?.Sources?.GetValueOrDefault("brapi"));
    }

    [Fact]
    public async Task TheSettingBringsBackTheOlderRouteAndItsOrder()
    {
        var net = new Net();
        await Instance(net, await Listed(("PETR4", "stock")), "yahoo").GetCorporateEventsAsync("PETR4", "1y", default);
        Assert.Equal("/api/quote/PETR4", Assert.Single(net.All, u => u.Host == "brapi.dev").AbsolutePath);
    }

    // 1B.2 Amount and identifier

    private static List<ServerCorporateEvent> Itub4() => MarketProxyService.ParseBrapi("ITUB4", BrapiKept.Of(
        Recorded("stocks-dividends.ITUB4").GetProperty("results")[0].GetProperty("data").Deserialize<BrapiDividends>(new JsonSerializerOptions(JsonSerializerDefaults.Web))));

    [Fact]
    public void TheAmountIsTheOnePaidAndThePreviousIdentifierIsKept()
    {
        var data = Recorded("stocks-dividends.ITUB4").GetProperty("results")[0].GetProperty("data");
        var before = MarketProxyService.ParseBrapiCashDividends("ITUB4", data);
        var now = Itub4().Where(e => e.Kind is "dividend" or "jcp").ToList();
        Assert.Equal(2, MarketProxyService.RestatementRule);
        Assert.Equal(data.GetProperty("cashDividends").EnumerateArray().Select(c => c.GetProperty("rawRate").GetDouble()), now.Select(e => e.AmountPerShare!.Value));
        Assert.Equal(before.Select(e => (e.Kind, e.ExDate, e.PaymentDate, e.RecordDate, e.Label)), now.Select(e => (e.Kind, e.ExDate, e.PaymentDate, e.RecordDate, e.Label)));
        // Every identifier of before still leads to the same event.
        Assert.All(before.Zip(now), p => Assert.True(p.First.Id == p.Second.Id ? p.Second.Aliases is null : p.Second.Aliases!.Contains(p.First.Id)));
        Assert.Equal(["2008-11-21", "2025-12-09"], before.Zip(now).Where(p => p.First.Id != p.Second.Id && string.CompareOrdinal(p.First.ExDate, "2008-06-30") >= 0)
            .Select(p => p.First.ExDate).Order());
    }

    [Fact]
    public void AnAmountFromBeforeTheCheckedPeriodSaysSo()
    {
        var events = Itub4().Where(e => e.Kind is "dividend" or "jcp").ToList();
        Assert.Contains(events, e => string.CompareOrdinal(e.ExDate, "2008-06-30") < 0);
        Assert.All(events, e => Assert.Equal(string.CompareOrdinal(e.ExDate, "2008-06-30") < 0, e.Marks?.Contains("raw_rate_unchecked") == true));
    }

    [Theory]
    [InlineData("MXRF11")]
    [InlineData("HGLG11")]
    public void TheIncomeOfAFundIsDatedByItsRecordDay(string ticker)
    {
        var rows = Recorded("fii-dividends." + ticker).GetProperty("dividends").Deserialize<BrapiFundDividend[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var events = MarketProxyService.ParseBrapi(ticker, BrapiKept.Of(rows));
        Assert.Equal(rows.Select(r => (r.LastDatePrior![..10], r.PaymentDate![..10], r.RawRate, "RENDIMENTO")),
            events.Select(e => (e.ExDate, e.PaymentDate!, e.AmountPerShare, e.Label)));
        Assert.All(events, e => Assert.Equal(("dividend", "brapi", e.ExDate), (e.Kind, e.Source, e.RecordDate!.Value.ToString("yyyy-MM-dd"))));
    }

    [Fact]
    public async Task ADocumentOfThePreviousRuleIsReplacedOnItsTurnAndKeepsTheIdentifier()
    {
        // The bonus of 10% was applied by the previous rule over a rounded amount: 0.36975 came out above the half.
        var old = Event("PETR4", "brapi", Day(200), 0.36975, Day(190), id: $"PETR4_dividend_{Day(200)}_0.3698");
        var net = new Net();
        net.Shares["PETR4"] = Data(Cash(Day(200), 0.36975, Day(190), rate: 0.336137), Stock("BONIFICACAO", 1.1, "1,1 para 1", 100));
        var repo = await Listed(("PETR4", "stock"), ("VALE3", "stock"));
        repo.Seed(Document("PETR4", restatement: 1, events: old));
        repo.Seed(Document("VALE3", restatement: 1, events: old with { Ticker = "VALE3" }));

        await Instance(net, repo, budget: "1").GetCorporateEventsCoverageAsync(["PETR4", "VALE3"], default);

        var document = repo.Peek("PETR4")!;
        Assert.Equal(2, document.Restatement);
        Assert.Equal(1, repo.Peek("VALE3")!.Restatement);
        var paid = Assert.Single(document.Events, e => e.Kind == "dividend");
        Assert.True(paid.Id == old.Id || paid.Aliases!.Contains(old.Id));
        // The rule that did not change for the feed does not have it asked again.
        Assert.DoesNotContain(net.All, u => u.Host.Contains("yahoo", StringComparison.Ordinal));
        // The next day's answer keeps what the document already knew.
        repo.Seed(repo.Peek("PETR4")! with { Sources = null, Events = [.. document.Events.Select(e => e.Kind == "dividend" ? e with { Aliases = TextSet.Of("older") } : e)] });
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4"], default);
        Assert.Contains("older", Assert.Single(repo.Peek("PETR4")!.Events, e => e.Kind == "dividend").Aliases!);
    }

    [Fact]
    public async Task APaymentDateThatIsADeadlineIsMarkedAndGivesWayToTheOneOfB3()
    {
        var net = new Net();
        net.Shares["PETR4"] = Data(Cash(Day(30), 1.5, Day(-40), more: ",\"paymentDateIsDeadline\":true,\"approvedOn\":\"" + Day(45) + "T03:00:00.000Z\""));
        var repo = await Listed(("PETR4", "stock"));
        var market = Instance(net, repo);
        var alone = Assert.Single(await market.GetCorporateEventsAsync("PETR4", "1y", default));
        Assert.Equal(Day(-40), alone.PaymentDate);
        Assert.Contains("payment_date_deadline", alone.Marks!);
        Assert.Equal(Today.AddDays(-45), alone.Announcement);

        var joined = Assert.Single(MarketProxyService.CanonicalizeServerEvents("PETR4", [Event("PETR4", "b3", Day(30), 1.5, Day(5)), alone], brapiFirst: true));
        Assert.Equal(("brapi", Day(5)), (joined.Source, joined.PaymentDate));
        Assert.Null(joined.Marks);
        Assert.Contains($"b3-{Day(30)}-1.5", joined.Aliases!);
    }

    [Fact]
    public void AnUndatedEventDoesNotSwallowTwoInstallments()
    {
        ServerCorporateEvent[] events = [Event("PETR4", "brapi", Day(60), 0.5), Event("PETR4", "b3", Day(60), 0.5, Day(30)), Event("PETR4", "b3", Day(60), 0.5, Day(10), id: "second")];
        var joined = MarketProxyService.CanonicalizeServerEvents("PETR4", events, brapiFirst: true);
        Assert.Equal([Day(30), Day(10)], joined.Select(e => e.PaymentDate!).Order(StringComparer.Ordinal));
    }

    // 1B.3 Quantity events and amortization

    [Fact]
    public async Task QuantityEventsComeFromBrapiAndTheFeedFillsWhatItDoesNotHave()
    {
        static long Unix(int daysAgo) => new DateTimeOffset(Today.AddDays(-daysAgo).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();
        var net = new Net
        {
            Feed = "{\"splits\":{\"a\":{\"date\":" + Unix(98) + ",\"numerator\":11,\"denominator\":10,\"splitRatio\":\"11:10\"}," +
                "\"b\":{\"date\":" + Unix(900) + ",\"numerator\":2,\"denominator\":1,\"splitRatio\":\"2:1\"}}}"
        };
        net.Shares["PETR4"] = Data(Cash(Day(200), 1.1, Day(190), rate: 1), string.Join(',',
            Stock("BONIFICACAO", 1.1, "1,1 para 1", 100), Stock("GRUPAMENTO", 0.1, "1 para 10", 400), Stock("DESDOBRAMENTO", 3, "3 para 1", 600),
            Stock("CIS RED CAP", 1, "1 para 1", 300), Stock("BONIFICACAO", 1.1, "1,1 para 1", 100),
            // A reverse split and a split of the same day that undo each other changed no quantity.
            Stock("GRUPAMENTO", 0.01, "1 para 100", 700), Stock("DESDOBRAMENTO", 100, "100 para 1", 700)));
        var events = await Instance(net, await Listed(("PETR4", "stock"))).GetCorporateEventsAsync("PETR4", "10y", default);

        Assert.Equal([("split", Day(900), 2d, 1d, "yahoo"), ("split", Day(599), 3, 1, "brapi"), ("split", Day(399), 1, 10, "brapi"), ("bonus", Day(99), 1.1, 1, "brapi")],
            events.Where(e => e.Kind is not "dividend").Select(e => (e.Kind, e.ExDate, e.Numerator!.Value, e.Denominator!.Value, e.Source)));
        // The dividend of before the bonus is the one paid then.
        Assert.Equal(1.1, Assert.Single(events, e => e.Kind == "dividend").AmountPerShare);
        // The other way around the feed wins and the same bonus is still one.
        Assert.Equal("yahoo", Assert.Single(MarketProxyService.CanonicalizeServerEvents("PETR4", [events.Single(e => e.Kind == "bonus"),
            events.Single(e => e.Kind == "bonus") with { Source = "yahoo", ExDate = Day(98), Numerator = 11, Denominator = 10 }])).Source);
    }

    [Fact]
    public async Task ACollectionWithoutTheFeedIsCompleteWhenBrapiToldTheQuantityEvents()
    {
        var net = new Net { FeedUp = false };
        net.Shares["PETR4"] = Data(Cash(Day(200), 1, Day(190)), Stock("BONIFICACAO", 1.1, "1,1 para 1", 100));
        net.Funds["MXRF11"] = Cash(Day(30), 0.1, Day(20), "RENDIMENTO");
        var batch = await Instance(net, await Listed(("PETR4", "stock"), ("MXRF11", "fii"))).GetCorporateEventsCoverageAsync(["PETR4", "MXRF11"], default);
        // The route of the funds does not have them: only the feed could tell.
        Assert.Equal(["MXRF11"], batch.Failed);
        Assert.Equal(["PETR4"], batch.CoveredFrom.Keys);
    }

    [Fact]
    public async Task AnAmortizationIsKeptInTheDocumentAndIsNotIncome()
    {
        var net = new Net();
        net.Funds["MXRF11"] = Cash(Day(30), 0.1, Day(20), "RENDIMENTO") + ",{\"symbol\":\"MXRF11\"," + Cash(Day(30), 2, Day(20), "AMORTIZAÇÃO")[1..];
        var repo = await Listed(("MXRF11", "fii"));
        var market = Instance(net, repo);
        Assert.Equal(0.1, Assert.Single((await market.GetCorporateEventsCoverageAsync(["MXRF11"], default)).Events["MXRF11"]).AmountPerShare);
        Assert.Equal(0.1, Assert.Single(await market.GetCorporateEventsAsync("MXRF11", "max", default)).AmountPerShare);
        Assert.Equal(0.1, Assert.Single((await market.ProbeBrapiDividendsAsync("MXRF11", default)).Events).AmountPerShare);
        Assert.Equal(2, Assert.Single(repo.Peek("MXRF11")!.Events, e => e.Kind == "amortization").AmountPerShare);
    }

    // 1B.4 Order, reconciled window, divergences and the official collection

    [Fact]
    public void BrapiWinsADuplicateAndTheOlderOrderStaysForTheSetting()
    {
        ServerCorporateEvent[] events = [Event("PETR4", "yahoo", Day(29), 1.001), Event("PETR4", "b3", Day(30), 1.0004, Day(20)), Event("PETR4", "brapi", Day(30), 1, Day(20))];
        var first = Assert.Single(MarketProxyService.CanonicalizeServerEvents("PETR4", events, brapiFirst: true));
        Assert.Equal(("brapi", 1d), (first.Source, first.AmountPerShare));
        Assert.Equal([events[1].Id, events[0].Id], first.Aliases!.Order());
        Assert.Equal("b3", Assert.Single(MarketProxyService.CanonicalizeServerEvents("PETR4", events)).Source);
        var fund = Assert.Single(MarketProxyService.CanonicalizeServerEvents("MXRF11", [Event("MXRF11", "cvm", Day(30), 0.1), Event("MXRF11", "brapi", Day(30), 0.1)], brapiFirst: true));
        Assert.Equal("brapi", fund.Source);
    }

    [Fact]
    public async Task AReconciledWindowStaysAsItIsAndTheDifferencesAreRecorded()
    {
        ServerCorporateEvent[] settled = [Event("PETR4", "b3", Day(400), 1, Day(390)), Event("PETR4", "b3", Day(300), 1, Day(290)),
            Event("PETR4", "b3", Day(200), 1, Day(190)), Event("PETR4", "b3", Day(100), 1, Day(90))];
        var net = new Net();
        net.Shares["PETR4"] = Data(string.Join(',', Cash(Day(400), 1.01, Day(388)), Cash(Day(300), 1.03, Day(290)), Cash(Day(200), 1, Day(180)),
            Cash(Day(150), 0.2, Day(140)), Cash(Day(10), 0.7, Day(1))));
        var repo = await Listed(("PETR4", "stock"));
        repo.Seed(Document("PETR4", "b3", events: settled));

        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4"], default);

        var document = repo.Peek("PETR4")!;
        Assert.Equal(settled, document.Events.Take(4));
        // What came after the window was never settled.
        Assert.Equal((Day(10), "brapi"), (document.Events[4].ExDate, document.Events[4].Source));
        Assert.Equal([(Day(300), "amount"), (Day(200), "payment"), (Day(150), "only_brapi"), (Day(100), "only_stored")],
            document.Divergences!.Select(d => (d.ExDate, d.Reason)));
        Assert.Equal((1d, 1.03, "b3"), (document.Divergences![0].Stored!.Value, document.Divergences[0].Brapi!.Value, document.Divergences[0].StoredSource));
    }

    [Theory]
    [InlineData("b3", 2.5, true)] // another source already had it
    [InlineData("b3", 1, false)]
    [InlineData("brapi", 2.5, null)] // the same source, by the previous rule
    public async Task AnUncheckedAmountNeverReplacesTheOneOfAnotherSource(string source, double stored, bool? diverges)
    {
        const string day = "2005-03-10";
        var net = new Net();
        net.Shares["PETR4"] = Data(Cash(day, 1, "2005-03-20", rate: 1) + "," + Cash(Day(30), 1, Day(20)));
        var repo = await Listed(("PETR4", "stock"));
        repo.Seed(Document("PETR4", events: Event("PETR4", source, day, stored, "2005-03-20")));
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4"], default);
        var document = repo.Peek("PETR4")!;
        var old = Assert.Single(document.Events, e => e.ExDate == day);
        Assert.Equal((source, diverges is null ? 1 : stored), (old.Source, old.AmountPerShare!.Value));
        Assert.Equal(diverges is null, old.Marks?.Contains("raw_rate_unchecked") == true);
        Assert.Equal(diverges == true ? 1 : 0, document.Divergences?.Count ?? 0);
        Assert.Equal(2, document.Events.Count);
    }

    private const string B3Payment = """{"code":"PETR","cashDividends":[{"isinCode":"BRPETRACNPR6","rate":"0,50","lastDatePrior":"22/09/2026","paymentDate":"07/10/2026"}]}""";

    [Fact]
    public async Task TheOfficialCollectionAsksBrapiInBatchesAndB3OnlyAddsToIt()
    {
        var net = new Net { B3 = B3Payment };
        net.Shares["PETR4"] = Data(Cash("2026-09-22", 0.5) + "," + Cash("2026-06-22", 0.4, "2026-07-07"));
        net.Shares["VALE3"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
        var repo = await Listed(("PETR4", "stock"), ("VALE3", "stock"));
        var market = Instance(net, repo);

        var step = await market.CollectBrapiDividendsAsync(["PETR4", "VALE3", "AAPL"], default);
        Assert.Equal((2, 0), (step!.Tickers, step.Gaps));
        Assert.Empty(step.Issues);
        Assert.True(await Sync(net, repo, market).SyncTickerAsync("PETR4", default));

        Assert.Equal(["stocks/dividends?PETR4,VALE3"], net.Counted);
        Assert.Equal([("2026-06-22", "brapi", "2026-07-07"), ("2026-09-22", "brapi", "2026-10-07")],
            repo.Peek("PETR4")!.Events.Select(e => (e.ExDate, e.Source, e.PaymentDate!)));
        // The same day, in another process: the answer is known and nothing is asked.
        var again = Instance(net, repo);
        Assert.Equal(0, (await again.CollectBrapiDividendsAsync(["PETR4", "VALE3"], default))!.Gaps);
        Assert.Single(net.Counted);
    }

    [Theory]
    [InlineData(false, true, true, 1)]
    [InlineData(true, false, true, 0)]
    [InlineData(false, false, false, 1)]
    public async Task ATickerIsPendingOnlyWhenNoSourceAnswered(bool brapi, bool b3, bool synced, int gaps)
    {
        var net = new Net { B3 = b3 ? B3Payment : null, Down = u => !brapi && u.Host == "brapi.dev" };
        net.Shares["PETR4"] = Data(Cash("2026-09-22", 0.5, "2026-10-07"));
        var repo = await Listed(("PETR4", "stock"));
        var market = Instance(net, repo);
        var step = await market.CollectBrapiDividendsAsync(["PETR4"], default);
        Assert.Equal(gaps, step!.Gaps);
        Assert.Equal(brapi ? [] : ["brapi_dividends_unavailable"], step.Issues);
        Assert.Equal(synced, await Sync(net, repo, market).SyncTickerAsync("PETR4", default));
    }

    // Without an answer: a failure that passes, one that stays and a ticker the provider does not have

    [Fact]
    public async Task AFailureThatPassesIsAskedAgainInTheSameRunAndInANewOne()
    {
        var left = 1;
        var net = new Net { Down = u => u.AbsolutePath.EndsWith("stocks/dividends", StringComparison.Ordinal) && Interlocked.Decrement(ref left) >= 0 };
        net.Shares["PETR4"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
        var repo = await Listed(("PETR4", "stock"));
        var step = await Instance(net, repo).CollectBrapiDividendsAsync(["PETR4"], default);
        Assert.Equal((0, 0), (step!.Gaps, step.NotCovered));
        Assert.Empty(step.Issues);

        left = int.MaxValue;
        repo = await Listed(("PETR4", "stock"));
        Assert.Equal(1, (await Instance(net, repo).CollectBrapiDividendsAsync(["PETR4"], default))!.Gaps);
        // The failure of today still holds for a reader, and not for a new run of the collection.
        left = 0;
        var asked = net.Counted.Length;
        await Instance(net, repo).GetCorporateEventsCoverageAsync(["PETR4"], default);
        Assert.Equal(asked, net.Counted.Length);
        Assert.Equal(0, (await Instance(net, repo).CollectBrapiDividendsAsync(["PETR4"], default))!.Gaps);
    }

    [Theory]
    [InlineData("\"status\":\"unknown\"", "stock", true)]
    [InlineData("\"status\":\"available\",\"subType\":\"stock\",\"availableData\":{\"stockDividends\":false}", "stock", true)]
    [InlineData("\"status\":\"available\",\"subType\":\"fii\",\"availableData\":{\"fiiDividends\":false}", "fii", true)]
    [InlineData("\"status\":\"available\",\"subType\":\"stock\",\"availableData\":{\"stockDividends\":true}", "stock", false)]
    [InlineData("\"status\":\"available\",\"subType\":\"stock\"", "stock", false)]
    [InlineData("\"status\":\"available\",\"subType\":\"etf\",\"availableData\":{\"stockDividends\":false,\"fiiDividends\":false}", "etf", false)]
    [InlineData(null, "stock", false)]
    public async Task OnlyWhatTheProviderSaysItDoesNotHaveIsToldWithoutFailing(string? coverage, string kind, bool lacks)
    {
        // An answer without the ticker is not a failure, so the route itself fails.
        var net = new Net { Down = u => u.AbsolutePath.EndsWith("/dividends", StringComparison.Ordinal) };
        if (coverage is not null) net.Coverage["TESA11"] = coverage;
        var repo = await Listed(("TESA11", kind));
        var market = Instance(net, repo);
        var step = await market.CollectBrapiDividendsAsync(["TESA11"], default);
        Assert.Equal((lacks ? 0 : 1, lacks ? 1 : 0), (step!.Gaps, step.NotCovered));
        Assert.Equal([lacks ? "brapi_dividends_not_covered" : "brapi_dividends_unavailable"], step.Issues);
        // B3 refuses it: it waits only when an answer could come.
        Assert.Equal(lacks, await Sync(net, repo, market).SyncTickerAsync("TESA11", default));
    }

    [Theory]
    [InlineData("bdr", false)]
    [InlineData("bdr", true)] // Each run is another process, and asks once.
    [InlineData("stock", false)]
    public async Task AnAnswerWithoutTheTickerIsNoIncomeAndNotAFailure(string kind, bool again)
    {
        // The request is answered, with the other ticker of the batch alone.
        var net = new Net { Coverage = { ["TESA34"] = $"\"status\":\"available\",\"subType\":\"{kind}\",\"availableData\":{{\"stockDividends\":true}}" } };
        net.Shares["PETR4"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
        var repo = await Listed(("PETR4", "stock"), ("TESA34", kind));
        if (again) await Instance(net, repo).CollectBrapiDividendsAsync(["PETR4", "TESA34"], default);
        var asked = net.Counted.Length;
        var market = Instance(net, repo);
        var step = await market.CollectBrapiDividendsAsync(["PETR4", "TESA34"], default);
        Assert.Equal((0, 0, 1), (step!.Gaps, step.NotCovered, step.Empty));
        Assert.Equal(["brapi_dividends_empty"], step.Issues);
        Assert.Equal(asked + 1, net.Counted.Length);
        Assert.True(await Sync(net, repo, market).SyncTickerAsync("PETR4", default));
        Assert.True(await Sync(net, repo, market).SyncTickerAsync("TESA34", default));
    }

    /// The reason of each ticker, in the process that collects and in another that only reads what was stored.
    [Theory]
    [InlineData("PETR4", "stock", "answered", null)]
    [InlineData("TESA34", "bdr", "not_covered", "not_covered")]
    [InlineData("TESA11", "fi-infra", "empty_list", null)]
    [InlineData("TESA11", "fi-infra", "empty_list_but_pays", "not_covered")]
    [InlineData("TESA34", "bdr", "left_out", null)] // The feed also has nothing: it pays nothing.
    [InlineData("TESA34", "bdr", "left_out_but_pays", "source_unavailable")]
    [InlineData("TESA34", "bdr", "left_out_feed_down", "source_unavailable")]
    [InlineData("PETR4", "stock", "down", "source_unavailable")]
    public async Task TheReasonAnIncomeIsNotConfirmedIsKeptForTheOtherProcesses(string ticker, string kind, string brapi, string? reason)
    {
        var net = new Net { FeedUp = brapi != "left_out_feed_down", Down = u => brapi == "down" && u.Host == "brapi.dev" };
        net.Coverage[ticker] = $"\"status\":\"available\",\"subType\":\"{kind}\",\"availableData\":{{\"stockDividends\":{(brapi == "not_covered" ? "false" : "true")}}}";
        net.Shares["VALE3"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
        if (brapi == "answered") net.Shares[ticker] = net.Shares["VALE3"];
        if (brapi.EndsWith("but_pays", StringComparison.Ordinal))
            net.Feed = $"{{\"dividends\":{{\"a\":{{\"amount\":0.5,\"date\":{new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-60)).ToUnixTimeSeconds()}}}}}}}";
        var repo = await Listed((ticker, kind), ("VALE3", "stock"));
        var market = Instance(net, repo);
        await market.CollectBrapiDividendsAsync([ticker, "VALE3"], default);
        foreach (var reader in new[] { market, Instance(net, repo) })
            Assert.Equal(reason, (await reader.GetCorporateEventsCoverageAsync([ticker], default)).IncomeGaps![ticker]);
        var asked = net.All.Length;
        var evidence = await new MarketEvidenceReader(repo, null!, PortfolioReleases.Empty).ReadMarketAsync(
            new("u", [], [new("t", "u", "2026-01-05", "Negociação", "Compra", ticker, "Ações BR", 10, 2, 20, 0, "Confirmado", "")], [], [], [], [], ""), default);
        Assert.Equal(reason, evidence.IncomeGaps![ticker]);
        Assert.Equal(asked, net.All.Length);
    }

    [Fact]
    public async Task WhatTheProviderUsedToAnswerAndNoLongerHasIsStillPending()
    {
        var net = new Net { Coverage = { ["PETR4"] = "\"status\":\"unknown\"" } };
        var repo = await Listed(("PETR4", "stock"));
        repo.Seed(Document("PETR4", events: Event("PETR4", "brapi", Day(60), 1)) with
        {
            Sources = new Dictionary<string, SourceCollection> { ["brapi"] = new(Instant(5), null) }
        });
        var market = Instance(net, repo);
        var step = await market.CollectBrapiDividendsAsync(["PETR4"], default);
        Assert.Equal((1, 0, 0), (step!.Gaps, step.NotCovered, step.Empty));
        Assert.Equal(["brapi_dividends_omitted"], step.Issues);
        Assert.False(await Sync(net, repo, market).SyncTickerAsync("PETR4", default));
    }

    /// The provider answered once that there is no income, and then leaves the ticker out of each answer.
    [Theory]
    [InlineData("{\"cashDividends\":[],\"stockDividends\":[]}", null, true)] // Of the older route, without the rule.
    [InlineData("{\"rule\":2,\"cashDividends\":[],\"stockDividends\":[]}", null, true)]
    [InlineData("{\"rule\":2,\"cashDividends\":[]}", null, true)]
    [InlineData("{\"cashDividends\":[{\"rate\":0.4,\"lastDatePrior\":\"2026-06-22\"}],\"stockDividends\":[]}", null, false)]
    [InlineData("{\"cashDividends\":[],\"stockDividends\":[{\"factor\":2,\"label\":\"DESDOBRAMENTO\",\"lastDatePrior\":\"2026-06-22\"}]}", null, false)]
    [InlineData("{\"cashDividends\":[],\"stockDividends\":[]}", "brapi", false)] // It had income before the empty answer.
    [InlineData("{\"cashDividends\":[],\"stockDividends\":[]}", "yahoo", false)]
    [InlineData("not json", null, false)]
    [InlineData("[]", null, false)]
    [InlineData(null, null, false)]
    public async Task LeftOutAfterAnEmptyAnswerIsStillNoIncome(string? kept, string? paidBy, bool empty)
    {
        var net = new Net { Coverage = { ["TEST34"] = "\"status\":\"available\",\"subType\":\"bdr\",\"availableData\":{\"stockDividends\":true}" } };
        net.Shares["FAKE3"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
        var repo = await Listed(("FAKE3", "stock"), ("TEST34", "bdr"));
        repo.Seed(Document("TEST34", events: paidBy is null ? [] : [Event("TEST34", paidBy, Day(60), 1)]) with
        {
            Sources = new Dictionary<string, SourceCollection> { ["brapi"] = new(Instant(5), null) },
            BrapiDividends = kept
        });
        // The second collection is of the same process, and the third of a new one. Each tells the same.
        var market = Instance(net, repo);
        foreach (var reader in new[] { market, market, Instance(net, repo) })
        {
            var step = await reader.CollectBrapiDividendsAsync(["FAKE3", "TEST34"], default);
            Assert.Equal((empty ? 0 : 1, 0, empty ? 1 : 0), (step!.Gaps, step.NotCovered, step.Empty));
            Assert.Equal([empty ? "brapi_dividends_empty" : "brapi_dividends_omitted"], step.Issues);
            // B3 refuses every one of them.
            Assert.Equal(empty, await Sync(net, repo, reader).SyncTickerAsync("TEST34", default));
            Assert.True(await Sync(net, repo, reader).SyncTickerAsync("FAKE3", default));
        }
        Assert.Equal(kept, repo.Peek("TEST34")!.BrapiDividends);
    }

    /// A failure is not an answer without the ticker, whatever was stored.
    [Fact]
    public async Task AFailureAfterAnEmptyAnswerIsStillPending()
    {
        var net = new Net { Down = u => u.AbsolutePath.EndsWith("/dividends", StringComparison.Ordinal) };
        var repo = await Listed(("TEST34", "bdr"));
        repo.Seed(Document("TEST34") with
        {
            Sources = new Dictionary<string, SourceCollection> { ["brapi"] = new(Instant(5), null) },
            BrapiDividends = "{\"cashDividends\":[],\"stockDividends\":[]}"
        });
        var market = Instance(net, repo);
        var step = await market.CollectBrapiDividendsAsync(["TEST34"], default);
        Assert.Equal((1, 0), (step!.Gaps, step.Empty));
        Assert.Equal(["brapi_dividends_unavailable"], step.Issues);
        Assert.False(await Sync(net, repo, market).SyncTickerAsync("TEST34", default));
    }

    private const string B3WithoutPayment = """{"code":"PETR","cashDividends":[{"isinCode":"BRPETRACNPR6","rate":"0,50","lastDatePrior":"22/09/2026"}]}""";

    /// What B3 refuses is told with its reason. It is pending only when brapi did not answer either.
    [Theory]
    [InlineData("PETR4", "stock", "missing_payment_date", true)]
    [InlineData("PETR4", "stock", "missing_payment_date", false)]
    [InlineData("PETR4", "stock", "history_cap", true)]
    [InlineData("PETR4", "stock", "history_cap", false)]
    [InlineData("PETR4", "stock", "http_error", true)]
    [InlineData("PETR4", "stock", "http_error", false)]
    [InlineData("HGLG11", "fii", "http_error", true)]
    [InlineData("TESA11", "fi-infra", "http_error", true)]
    [InlineData("TESB11", "etf", "http_error", true)]
    [InlineData("ROXO34", "bdr", "http_error", true)]
    public async Task ARefusalOfB3IsADiagnosisWhenBrapiAnswered(string ticker, string kind, string reason, bool brapi)
    {
        var net = new Net
        {
            B3 = reason switch { "missing_payment_date" => B3WithoutPayment, "history_cap" => B3Payment, _ => null },
            Down = u => !brapi && u.Host == "brapi.dev"
        };
        (kind is "stock" or "bdr" ? net.Shares : net.Funds)[ticker] =
            kind is "stock" or "bdr" ? Data(Cash("2026-06-22", 0.4, "2026-07-07")) : Cash("2026-06-22", 0.4, "2026-07-07", "RENDIMENTO");
        var repo = await Listed((ticker, kind));
        var old = new DateOnly(1996, 1, 1);
        if (reason == "history_cap")
            repo.Seed(Document(ticker, events: [.. Enumerable.Range(0, OfficialDividendCacheSyncService.HistoryCap).Select(i =>
                Event(ticker, "b3", old.AddDays(i * 10).ToString("yyyy-MM-dd"), 0.1 + i / 1000d, old.AddDays(i * 10).ToString("yyyy-MM-dd")))]));
        else if (reason == "missing_payment_date")
            repo.Seed(Document(ticker, chosen: "b3", events: Event(ticker, "b3", "2026-03-20", 0.3, "2026-04-20")));
        var market = Instance(net, repo);
        await market.CollectBrapiDividendsAsync([ticker], default);
        var before = repo.Peek(ticker)?.Events;

        List<string> refused = [];
        Assert.Equal(brapi, await Sync(net, repo, market).SyncTickerAsync(ticker, default, onB3Refusal: refused.Add));

        Assert.Equal([reason], refused);
        Assert.Equal(before, repo.Peek(ticker)?.Events);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task TheRoutineTellsTheRefusalOfB3BesideTheStepOfBrapi()
    {
        var config = new ConfigurationBuilder().Build();
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-refusal-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        async Task<JsonElement> Run(bool brapi)
        {
            var net = new Net { Down = u => !brapi && u.Host == "brapi.dev" };
            net.Shares["PETR4"] = Data(Cash("2026-06-22", 0.4, "2026-07-07"));
            var repo = await Listed(("PETR4", "stock"));
            var market = Instance(net, repo);
            var routines = new MarketRoutines(new JobReservations(new FirestoreDbFactory(db), config), config, null!, null!, null!, null!, market,
                Sync(net, repo, market), repo, null!, null!, null!, null!, null!, NullLogger<MarketRoutines>.Instance, PortfolioReleases.Empty);
            return (await routines.Official(new(["PETR4"], SyncCotahist: false, SyncPtax: false, SyncCvmFii: false, SyncUsCloses: false), default)).Body;
        }
        static JsonElement B3(JsonElement body) => body.GetProperty("partitions").EnumerateArray().Single(p => p.GetProperty("source").GetString() == "b3.dividends");

        var failed = await Run(brapi: false);
        Assert.False(failed.GetProperty("synced").GetBoolean());
        Assert.Equal("dividends", Assert.Single(failed.GetProperty("pending").EnumerateArray()).GetString());
        Assert.Equal("http_error", Assert.Single(B3(failed).GetProperty("issues").EnumerateArray()).GetString());

        var covered = await Run(brapi: true);
        Assert.True(covered.GetProperty("synced").GetBoolean());
        Assert.Empty(covered.GetProperty("pending").EnumerateArray());
        Assert.Equal((1, 1), (B3(covered).GetProperty("tickers").GetInt32(), B3(covered).GetProperty("refused").GetInt32()));
        Assert.Equal("http_error", Assert.Single(B3(covered).GetProperty("issues").EnumerateArray()).GetString());
        Assert.DoesNotContain("PETR", covered.GetRawText());
    }

    [Fact]
    public async Task WithTheSettingOnTheFeedTheOfficialCollectionIsTheOneOfBefore()
    {
        var net = new Net();
        var market = Instance(net, await Listed(("PETR4", "stock")), "yahoo");
        Assert.Null(await market.CollectBrapiDividendsAsync(["PETR4"], default));
        Assert.Empty(net.All);
    }

    // What is stored and what is not told

    [Fact]
    public void AliasesMarksAndDivergencesStayInTheDocument()
    {
        var ev = Event("PETR4", "brapi", Day(30), 1) with { Aliases = TextSet.Of("b", "a", "b"), Marks = TextSet.Of("raw_rate_unchecked") };
        Assert.Equal(ev, ev with { Aliases = TextSet.Of("a", "b") });
        Assert.NotEqual(ev, ev with { Aliases = null });
        var json = JsonSerializer.Serialize(ev, JsonSerializerOptions.Web);
        Assert.DoesNotContain("aliases", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("marks", json, StringComparison.OrdinalIgnoreCase);

        var stored = FirestoreSharedMarketRepository.EventPayload(ev);
        Assert.Equal(new List<object> { "a", "b" }, stored["aliases"]);
        Assert.Equal(ev, Assert.Single(FirestoreSharedMarketRepository.ParseCorporateEvents("PETR4", new() { ["events"] = new List<object> { stored } })));
        Assert.DoesNotContain("aliases", FirestoreSharedMarketRepository.EventPayload(ev with { Aliases = null }).Keys);

        DividendDivergence[] divergences = [new(Day(30), "dividend", "amount", "b3", 1, 1.03, Day(20), null)];
        var payload = FirestoreSharedMarketRepository.DivergencesPayload(divergences);
        Assert.Equal(["sources"], payload.Keys);
        Assert.Equal(divergences, FirestoreSharedMarketRepository.ParseDivergences(payload));
        // The list next to the sources is not one of them.
        Assert.Empty(FirestoreSharedMarketRepository.ParseSources(payload)!);
    }
}
