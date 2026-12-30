using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The catalog of B3 comes whole from the list of tickers, once a day, and everything else reads what was stored.
public sealed class BrapiCatalogTests : IDisposable
{
    private const string NoRenames = "{\"results\":[],\"count\":0}";
    private readonly List<MemoryCache> _caches = [];
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public List<object> Tickers { get; init; } = [];
        public string Renames { get; init; } = NoRenames;
        public string? Search { get; init; }
        public bool Down { get; set; }
        public Uri[] Asked(string end) { lock (_asked) return [.. _asked.Where(u => u.AbsolutePath.EndsWith(end, StringComparison.Ordinal))]; }
        public bool Keyed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri);
            Keyed |= request.Headers.Authorization != null;
            if (uri.Host != "brapi.dev")
                return Task.FromResult(Search is null ? new(HttpStatusCode.BadGateway) : Json(Search));
            if (Down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            if (uri.AbsolutePath.EndsWith("/renames", StringComparison.Ordinal)) return Task.FromResult(Json(Renames));
            if (uri.AbsolutePath != "/api/v2/tickers") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            int page = int.Parse(query["page"].ToString()), limit = int.Parse(query["limit"].ToString());
            return Task.FromResult(Json(JsonSerializer.Serialize(new
            {
                results = Tickers.Skip((page - 1) * limit).Take(limit),
                pagination = new { page, limit, totalItems = Tickers.Count, totalPages = 1 + (Tickers.Count - 1) / limit, hasNextPage = page * limit < Tickers.Count }
            })));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static object Ticker(string symbol, string? subType, string? sector = null, double? volume = 10, string? name = null,
        string? raw = null, bool active = true, double? cap = null) => new
        {
            symbol,
            isin = "BR" + symbol,
            name = name ?? "Teste " + symbol,
            assetType = "stock",
            subType,
            sector = raw,
            b3Classification = sector is null ? null : new { sector },
            isActive = active,
            logoUrl = $"https://icons.brapi.dev/icons/{symbol}.svg",
            quote = new { lastPrice = (double?)10.5, changePercent = (double?)null, volume, marketCap = cap }
        };

    /// Each call is a new process: only the repository is shared.
    private MarketProxyService Instance(Net net, InMemorySharedMarketRepository? repo = null, Clock? clock = null, string? key = "test-key")
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        var client = new BrapiClient(new StubHttpClientFactory(net), new(cache, repo), () => key);
        return new(new StubHttpClientFactory(net), cache, repo, brapi: client, tickers: new(client, repo, clock: clock));
    }

    private static async Task<JsonElement> Read(MarketProxyService market, string kind = "todos", string? search = null, string? sector = null,
        int size = 60, int page = 1, string? cursor = null) =>
        JsonSerializer.SerializeToElement(await market.GetCatalogAsync(kind, search, sector, size, page, default, cursor), JsonSerializerOptions.Web);

    private static string[] Symbols(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("symbol").GetString()!)];

    [Fact]
    public async Task TheWholeListIsReadInTwoPagesOnceADayWithoutSpendingTheQuota()
    {
        var net = new Net { Tickers = [.. Enumerable.Range(0, 2300).Select(i => Ticker($"T{(char)('A' + i / 676)}{(char)('A' + i / 26 % 26)}{(char)('A' + i % 26)}3", "stock"))] };
        var repo = new InMemorySharedMarketRepository();
        var clock = new Clock();
        var market = Instance(net, repo, clock);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Read(market, "acoes")));
        var page = await Read(market, "acoes");
        Assert.Equal(2300, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(2300, page.GetProperty("eligibleTotal").GetInt32());
        // Another process of the same day reads what was stored.
        Assert.Equal(2300, (await Read(Instance(net, repo, clock), "acoes")).GetProperty("totalCount").GetInt32());
        Assert.Equal(["1", "2"], net.Asked("/tickers").Select(u => Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(u.Query)["page"].ToString()));
        Assert.Single(net.Asked("/renames"));
        Assert.Empty(net.Asked("/quote/list"));
        Assert.False(net.Keyed);
        Assert.Null(repo.Spend);
        Assert.Equal(0, repo.SpendCalls);

        clock.Now = clock.Now.AddDays(1);
        await Read(market, "acoes");
        Assert.Equal(4, net.Asked("/tickers").Length);
    }

    [Theory]
    [InlineData("stock", "Ações BR", "acoes", "EQUITY")]
    [InlineData("unit", "Ações BR", "acoes", "EQUITY")]
    [InlineData("fii", "FIIs", "fiis", "FII")]
    [InlineData("etf", "ETFs", "etfs", "ETF")]
    [InlineData("bdr", "BDRs", "bdrs", "BDR")]
    [InlineData("fi-infra", "Previdência / Outros", null, "FI-INFRA")]
    [InlineData("fi-agro", "Previdência / Outros", null, "FI-AGRO")]
    [InlineData("fip", "Previdência / Outros", null, "FIP")]
    [InlineData("fidc", "Previdência / Outros", null, "FIDC")]
    public async Task TheSubtypeDecidesTheClassAndNotTheCode(string subType, string expected, string? market, string quoteType)
    {
        // The same ending for every kind: a code that ends in 11 says nothing.
        var service = Instance(new() { Tickers = [Ticker("TEST11", subType)] });
        var item = Assert.Single((await Read(service)).GetProperty("items").EnumerateArray());
        Assert.Equal((expected, quoteType), (item.GetProperty("assetClass").GetString(), item.GetProperty("quoteType").GetString()));
        foreach (var kind in new[] { "acoes", "fiis", "etfs", "bdrs" })
            Assert.Equal(kind == market ? 1 : 0, (await Read(service, kind)).GetProperty("items").GetArrayLength());
        Assert.Equal(expected, Assert.Single(await service.GetUnifiedSearchAsync("TEST11", null, default)).AssetClass);
    }

    [Fact]
    public async Task FractionalInactiveAndUnclassifiedRowsStayOut()
    {
        var page = await Read(Instance(new()
        {
            Tickers = [Ticker("PETR4", "stock"), Ticker("PETR4F", "stock"), Ticker("B3SA3F", "stock"),
                Ticker("GONE3", "stock", active: false), Ticker("NEWX11", "something-new"), Ticker("WARR11", "warrant")]
        }));
        Assert.Equal(["PETR4"], Symbols(page));
        Assert.Equal(1, page.GetProperty("unknownCount").GetInt32());
    }

    [Fact]
    public async Task ThePageKeepsItsFieldsItsOrderAndItsCursor()
    {
        var net = new Net { Tickers = [Ticker("TSTA3", "stock", volume: 5), Ticker("TSTB3", "stock", volume: null), Ticker("TSTC3", "stock", volume: 9)] };
        var clock = new Clock();
        var market = Instance(net, clock: clock);
        var first = await Read(market, size: 2);
        Assert.Equal(["items", "totalCount", "rawTotal", "eligibleTotal", "unknownCount", "rawRead", "totalKnown", "status", "revision",
            "nextCursor", "hasMore", "sectors", "brapiTokenConfigured", "fetchedAt"], first.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["TSTC3", "TSTA3"], Symbols(first));
        Assert.Equal(("continue", true), (first.GetProperty("status").GetString(), first.GetProperty("hasMore").GetBoolean()));
        var item = first.GetProperty("items")[0];
        Assert.Equal(10.5, item.GetProperty("price").GetDouble());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("changePct").ValueKind); // null in the source, never zero
        Assert.Equal(JsonValueKind.Null, item.GetProperty("marketCap").ValueKind);

        var cursor = first.GetProperty("nextCursor").GetString();
        var last = await Read(market, size: 2, page: 2, cursor: cursor);
        Assert.Equal(["TSTB3"], Symbols(last));
        Assert.Equal(("end", false), (last.GetProperty("status").GetString(), last.GetProperty("hasMore").GetBoolean()));
        Assert.Equal("expired", (await Read(market, search: "TST", size: 2, page: 2, cursor: cursor)).GetProperty("status").GetString());
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("expired", (await Read(market, size: 2, page: 2, cursor: cursor)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheSectorIsTheOneOfB3AndEachOneOfferedFilters()
    {
        var market = Instance(new()
        {
            Tickers = [Ticker("PETR4", "stock", "Petróleo, Gás e Biocombustíveis", raw: "Energy Minerals"),
                Ticker("ITUB4", "stock", "Financeiro", raw: "Finance"), Ticker("MXRF11", "fii")]
        });
        var all = await Read(market);
        Assert.Equal(["Financeiro", "Petróleo, Gás e Biocombustíveis"], all.GetProperty("sectors").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("FIIs", all.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("symbol").GetString() == "MXRF11").GetProperty("sector").GetString());
        // The endpoint takes the comma out of what it receives. The name the older list used still filters.
        foreach (var asked in new[] { "Petróleo, Gás e Biocombustíveis", "Petróleo Gás e Biocombustíveis", "Energy Minerals" })
            Assert.Equal(["PETR4"], Symbols(await Read(market, sector: asked)));
    }

    [Fact]
    public async Task SearchAnswersFromTheStoredCatalogWhenTheProviderIsDownAndSaysWhenItWasCollected()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddDays(-1) };
        var repo = new InMemorySharedMarketRepository();
        var net = new Net { Tickers = [Ticker("PETR4", "stock", name: "PETROLEO BRASILEIRO"), Ticker("VALE3", "stock")] };
        await Read(Instance(net, repo, clock));
        var collected = clock.Now;
        clock.Now = clock.Now.AddDays(1);
        net.Down = true;

        var market = Instance(net, repo, clock);
        var hit = Assert.Single(await market.GetUnifiedSearchAsync("petróleo", null, default));
        Assert.Equal(("PETR4", "brapi", 10.5), (hit.Symbol, hit.Source, hit.Price));
        Assert.Equal(collected, hit.Trace!.CollectedAt);
        Assert.Equal(collected, (await Read(market)).GetProperty("fetchedAt").GetDateTimeOffset());
        // A source that is down is not insisted on for each search.
        await market.GetUnifiedSearchAsync("VALE", null, default);
        Assert.Equal(2, net.Asked("/tickers").Length);
        clock.Now = clock.Now.AddMinutes(16);
        net.Down = false;
        Assert.Equal(clock.Now, (await Read(market)).GetProperty("fetchedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task WithoutAnyCatalogThePageIsInterruptedAndTheSearchUsesTheOtherSource()
    {
        var market = Instance(new() { Down = true, Search = "{\"quotes\":[{\"symbol\":\"BOVA11.SA\",\"quoteType\":\"ETF\",\"exchange\":\"SAO\"}]}" });
        var page = await Read(market);
        Assert.Equal("interrupted", page.GetProperty("status").GetString());
        Assert.False(page.GetProperty("totalKnown").GetBoolean());
        var hit = Assert.Single(await market.GetUnifiedSearchAsync("BOVA11", null, default));
        Assert.Equal(("ETFs", "BRL", "yahoo"), (hit.AssetClass, hit.Currency, hit.Source));
    }

    [Fact]
    public async Task TheCatalogCorrectsTheClassTheOtherSourceGuessed()
    {
        // Yahoo finds by a name the catalog does not have, and its code alone would be read as a real estate fund.
        var market = Instance(new()
        {
            Tickers = [Ticker("KLBN11", "unit")],
            Search = "{\"quotes\":[{\"symbol\":\"KLBN11.SA\",\"quoteType\":\"EQUITY\",\"exchange\":\"SAO\",\"longname\":\"Outro nome\"}]}"
        });
        var hit = Assert.Single(await market.GetUnifiedSearchAsync("outro", null, default));
        Assert.Equal(("Ações BR", "brapi"), (hit.AssetClass, hit.Source));
    }

    [Fact]
    public async Task ARenameTheApiDoesNotKnowIsANoticeAndChangesNothing()
    {
        var net = new Net
        {
            Tickers = [Ticker("NEWA3", "stock")],
            Renames = "{\"results\":[{\"oldSymbol\":\"OLDB3\",\"newSymbol\":\"NEWB3\",\"canonicalSymbol\":\"NEWB3\",\"effectiveDate\":\"2025-01-10T03:00:00.000Z\",\"conversionRatio\":null}," +
                "{\"oldSymbol\":\"OLDA3\",\"newSymbol\":\"NEWA3\",\"canonicalSymbol\":\"NEWA3\",\"effectiveDate\":\"2026-02-03\",\"conversionRatio\":1}," +
                "{\"oldSymbol\":\"IRCP\",\"newSymbol\":\"IRS\",\"canonicalSymbol\":\"IRS\",\"effectiveDate\":\"2021-12-22\"}]}"
        };
        var repo = new InMemorySharedMarketRepository();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        BrapiCatalog Process() => new(new(new StubHttpClientFactory(net), new(cache, repo), () => null), repo);

        // Nothing collected yet is not the same as no rename.
        Assert.Equal(new TickerRenameNotice(null, null), await Process().ReadRenamesAsync(default));
        Assert.Empty(net.Asked("/renames"));
        await Process().ReadAsync(default);
        var notice = await Process().ReadRenamesAsync(default);
        Assert.NotNull(notice.CheckedAt);
        Assert.Equal([new("OLDA3", "NEWA3", "2026-02-03", 1), new("OLDB3", "NEWB3", "2025-01-10", null)], notice.Pending!);
    }

    [Fact]
    public void TheStoredPartsAreReadOnlyWhenTheyAreAllOfTheSameCollection()
    {
        var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var parts = FirestoreSharedMarketRepository.SharedListPayloads(new(at, ["[1]", "[2]"]));
        var list = FirestoreSharedMarketRepository.ParseSharedList(parts)!;
        Assert.Equal(at, list.CollectedAt);
        Assert.Equal(["[1]", "[2]"], list.Parts);
        Assert.Null(FirestoreSharedMarketRepository.ParseSharedList([parts[0]]));
        var other = FirestoreSharedMarketRepository.SharedListPayloads(new(at.AddDays(1), ["[1]", "[2]"]));
        Assert.Null(FirestoreSharedMarketRepository.ParseSharedList([parts[0], other[1]]));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task TheRealStoreKeepsTheListAndNotTheEntriesOfTheAdministrator()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder
        {
            ProjectId = "demo-catalog-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        Assert.Null(await repo.GetSharedListAsync("tickers", default));
        await repo.UpsertCatalogEntryAsync(new("PETR4", "Teste", "Ações BR", "Teste", "BRL", null, ""), default);
        var at = DateTimeOffset.UtcNow;
        await repo.SaveSharedListAsync("tickers", new(at, ["[1]", "[2]", "[3]"]), default);
        await repo.SaveSharedListAsync("tickers", new(at.AddDays(1), ["[4]", "[5]"]), default);
        var list = (await repo.GetSharedListAsync("tickers", default))!;
        Assert.Equal(["[4]", "[5]"], list.Parts);
        Assert.Equal(at.AddDays(1), list.CollectedAt);
        Assert.True((await db.Document("market/shared/catalog/PETR4").GetSnapshotAsync()).Exists);
    }
}
