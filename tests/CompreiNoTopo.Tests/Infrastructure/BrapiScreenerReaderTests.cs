using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Settings;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The screener over synthetic answers in the form the provider publishes, and over the ones recorded with the key for its test tickers.
public sealed class BrapiScreenerReaderTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly List<BrapiScreenerReader> _readers = [];
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly Clock _clock = new();
    private readonly Net _net = new();

    public void Dispose()
    {
        _readers.ForEach(r => r.Dispose());
        _cache.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public object[] Tickers { get; set; } = [];
        public object?[] Rows { get; set; } = [];
        /// By the assetType asked, when each has its own.
        public Dictionary<string, object?[]>? Kinds { get; set; }
        public string? FailsKind { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        /// From this page on the provider fails.
        public int FailsFrom { get; set; } = int.MaxValue;
        public string? Body { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public string[] Screens { get { lock (_asked) return [.. _asked.Where(u => u.AbsolutePath.EndsWith("/screener", StringComparison.Ordinal)).Select(u => Uri.UnescapeDataString(u.PathAndQuery))]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri);
            if (uri.AbsolutePath.EndsWith("/renames", StringComparison.Ordinal)) return Json("{\"results\":[]}");
            var screen = uri.AbsolutePath.EndsWith("/screener", StringComparison.Ordinal);
            if (screen && Hold is { } hold) await hold.Task.WaitAsync(ct);
            var query = QueryHelpers.ParseQuery(uri.Query);
            int page = int.Parse(query["page"].ToString()), limit = int.Parse(query["limit"].ToString());
            if (screen && (Status != HttpStatusCode.OK || page >= FailsFrom || FailsKind is { } failing && query["assetType"] == failing))
                return new(Status == HttpStatusCode.OK ? HttpStatusCode.BadGateway : Status) { Content = new StringContent("{}") };
            if (screen && Body is not null) return Json(Body);
            var rows = !screen ? Tickers : Kinds?.GetValueOrDefault(query["assetType"].ToString(), []) ?? Rows;
            return Json(JsonSerializer.Serialize(new
            {
                results = rows.Skip((page - 1) * limit).Take(limit),
                pagination = new { page, limit, totalItems = rows.Length, totalPages = (rows.Length + limit - 1) / limit, hasNextPage = page * limit < rows.Length }
            }));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static object Listed(string symbol, string? subType = "stock", string? sector = null, string? name = null, string? english = null, bool active = true) => new
    {
        symbol,
        name = name ?? "Teste " + symbol,
        subType,
        sector = english,
        b3Classification = sector is null ? null : new { sector },
        isActive = active,
        quote = new { lastPrice = 1.0, changePercent = 1.0, volume = 1.0, marketCap = (double?)null }
    };

    private static object Stock(string symbol, double? roe = null, double? pe = null, double? cap = null, double? ev = null, string? subType = "stock") => new
    {
        symbol,
        name = "Fonte " + symbol,
        subType,
        quote = new { lastPrice = 10.5, changePercent = 2.81, volume = 1.0, marketCap = cap },
        metrics = new { returnOnEquity = roe, trailingPE = pe, enterpriseToEbitda = ev }
    };

    private static object Fund(string symbol, string? segment = null, double? traded = null, double? nav = null) => new
    {
        symbol,
        name = "Fonte " + symbol,
        subType = "fii",
        quote = new { lastPrice = 100.0, changePercent = (double?)null },
        fund = new { cnpj = "1", type = "fii", segment },
        metrics = new { averageDailyTradedValue = traded, priceToNav = nav, dividendYield = 0.095, lastDividend = 0.8, equity = 1.5e9, totalInvestors = 1000, priceChange12m = -0.07 }
    };

    private BrapiScreenerReader Reader(ISettings? settings = null)
    {
        var client = new BrapiClient(new StubHttpClientFactory(_net), new(_cache, _repo), () => "test-key");
        var reader = new BrapiScreenerReader(client, new(client, clock: _clock), clock: _clock, settings: settings);
        _readers.Add(reader);
        return reader;
    }

    private static ScreenerQuery Query(ScreenerMarket market = ScreenerMarket.Stocks, string? search = null, string? sector = null, string? sortBy = null,
        bool descending = true, int page = 1, int limit = 20, params (string Key, double? Min, double? Max)[] ranges) =>
        new(market, search, sector, sortBy ?? ScreenerIndicators.DefaultSort(market), descending, page, limit,
            ranges.ToDictionary(r => r.Key, r => new ScreenerRange(r.Min, r.Max)));

    private static async Task<ScreenerReading> Read(BrapiScreenerReader reader, ScreenerQuery query)
    {
        var reading = await reader.ReadAsync(query, default);
        Assert.Null(reading.Reason);
        return reading.Value!;
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private static string[] Symbols(ScreenerReading page) => [.. page.Items.Select(i => i.Symbol)];

    [Fact]
    public async Task TheLimitLeavesInTheUnitOfTheProviderAndTheAnswerComesInPercentagePoints()
    {
        _net.Rows = [Stock("AAAA3", roe: 0.29, pe: 8, cap: 5e9), Stock("BBBB3", roe: 0.18), Stock("CCCC3", roe: 0.1), Stock("DDDD3")];
        var page = await Read(Reader(), Query(ranges: [("roePct", 15, null), ("marketCapBn", null, null)]));
        Assert.Equal("/api/v2/stocks/screener?sortBy=symbol&sortOrder=asc&page=1&limit=200&returnOnEquityMin=0.15", Assert.Single(_net.Screens));
        // What the provider should have left out is left out here too.
        Assert.Equal(["AAAA3", "BBBB3"], Symbols(page));
        Assert.True(page is { TotalCount: 2, Page: 1, HasMore: false, Source: "brapi" });
        var first = page.Items[0];
        Assert.True(first is { Price: 10.5, ChangePct: 2.81, AssetClass: "Ações BR" });
        Assert.Equal((29, 8, 5), (first.Metrics["roePct"], first.Metrics["pl"], first.Metrics["marketCapBn"]));
        Assert.Equal(ScreenerIndicators.Stocks.Order(), first.Metrics.Keys.Order());
        Assert.Null(first.Metrics["evEbitda"]);
    }

    [Theory]
    [InlineData("stocks-screener.PETR4")]
    [InlineData("stocks-screener.PETR4.limites")]
    public async Task TheRecordedStockFillsEveryIndicator(string recording)
    {
        _net.Body = Recorded(recording);
        var stock = Assert.Single((await Read(Reader(), Query(ranges: [("marketCapBn", 1, null), ("pl", null, 1000)]))).Items);
        Assert.Equal(("PETR4", "Petróleo, Gás e Biocombustíveis", 41.8, -0.74), (stock.Symbol, stock.Sector, stock.Price, stock.ChangePct));
        Assert.Equal(new Dictionary<string, double?>
        {
            ["pl"] = 3.865124,
            ["pvp"] = 1.075385,
            ["dividendYieldPct"] = 12.2247,
            ["roePct"] = 27.822778,
            ["netMarginPct"] = 23.848528,
            ["ebitdaMarginPct"] = 49.12635,
            ["netDebtToEbitda"] = 1.034688,
            ["evEbitda"] = 2.907409,
            ["revenueGrowthPct"] = 20.041673,
            ["marketCapBn"] = 577.684238
        }.OrderBy(m => m.Key), stock.Metrics.OrderBy(m => m.Key));
    }

    [Theory]
    [InlineData("funds-screener.HGLG11")]
    [InlineData("funds-screener.HGLG11.limites")]
    public async Task TheRecordedFundFillsEveryIndicator(string recording)
    {
        _net.Body = Recorded(recording);
        var fund = Assert.Single((await Read(Reader(), Query(ScreenerMarket.RealEstateFunds, ranges: [("equityBn", 1, null), ("dividendYieldPct", 1, null)]))).Items);
        Assert.Equal(("HGLG11", "Multicategoria", 148.99, -0.49), (fund.Symbol, fund.Sector, fund.Price, fund.ChangePct));
        Assert.Equal(new Dictionary<string, double?>
        {
            ["pvp"] = 0.892647,
            ["dividendYieldPct"] = 9.1416,
            ["lastDividend"] = 1.17,
            ["equityBn"] = 7.799559,
            ["totalInvestors"] = 631025,
            ["dailyTradedValueMn"] = 17.634307,
            ["change12mPct"] = -5.4332
        }.OrderBy(m => m.Key), fund.Metrics.OrderBy(m => m.Key));
    }

    [Fact]
    public async Task TheRecordedAnswerWithNothingFoundIsAnEmptyList()
    {
        _net.Body = Recorded("stocks-screener.PETR4.vazio");
        Assert.True(await Read(Reader(), Query(ranges: [("roePct", 100_000, null)])) is { Items.Count: 0, TotalCount: 0, HasMore: false });
    }

    [Fact]
    public async Task EveryKeyOfTheContractHasALimitAtTheProvider()
    {
        _net.Rows = [];
        var reader = Reader();
        await Read(reader, Query(ranges: [.. ScreenerIndicators.Stocks.Select(k => (k, (double?)1, (double?)29))]));
        Assert.EndsWith("&dividendYieldMin=0.01&dividendYieldMax=0.29&ebitdaMarginMin=0.01&ebitdaMarginMax=0.29&enterpriseToEbitdaMin=1&enterpriseToEbitdaMax=29" +
            "&marketCapMin=1000000000&marketCapMax=29000000000&netDebtToEbitdaMin=1&netDebtToEbitdaMax=29&netMarginMin=0.01&netMarginMax=0.29&trailingPEMin=1&trailingPEMax=29" +
            "&priceToBookMin=1&priceToBookMax=29&revenueGrowthMin=0.01&revenueGrowthMax=0.29&returnOnEquityMin=0.01&returnOnEquityMax=0.29", _net.Screens[^1]);
        await Read(reader, Query(ScreenerMarket.RealEstateFunds, ranges: [.. ScreenerIndicators.RealEstateFunds.Select(k => (k, (double?)1, (double?)29))]));
        Assert.Equal("/api/v2/funds/screener?assetType=fii&sortBy=symbol&sortOrder=asc&page=1&limit=200&priceChange12mMin=0.01&priceChange12mMax=0.29" +
            "&averageDailyTradedValueMin=1000000&averageDailyTradedValueMax=29000000&dividendYieldMin=0.01&dividendYieldMax=0.29&equityMin=1000000000&equityMax=29000000000" +
            "&lastDividendMin=1&lastDividendMax=29&priceToNavMin=1&priceToNavMax=29&totalInvestorsMin=1&totalInvestorsMax=29", _net.Screens[^1]);
    }

    [Fact]
    public async Task TheTimeAnAnswerIsKeptComesFromTheSettings()
    {
        _net.Rows = [Stock("AAAA3")];
        var store = new MemorySettingsStore();
        store.Set("market.screenerSeconds", 300m);
        ISettings settings = new PlatformSettings(store, _ => null, _clock, NullLogger<PlatformSettings>.Instance);
        settings.Accept(store.Stored);
        var reader = Reader(settings);
        await Read(reader, Query());
        _clock.Now += TimeSpan.FromSeconds(299);
        await Read(reader, Query());
        Assert.Single(_net.Screens);
        _clock.Now += TimeSpan.FromSeconds(1);
        await Read(reader, Query());
        Assert.Equal(2, _net.Screens.Length);
    }

    [Fact]
    public async Task TheSameQuestionIsAskedOnceInFifteenMinutes()
    {
        _net.Rows = [Stock("AAAA3", cap: 1e9), Stock("BBBB3", cap: 2e9)];
        var reader = Reader();
        var first = await Read(reader, Query(ranges: [("pl", null, 10), ("roePct", 1, null)]));
        _clock.Now += TimeSpan.FromMinutes(14);
        Assert.Equal(first.FetchedAt, (await Read(reader, Query(ranges: [("roePct", 1, null), ("pl", null, 10)]))).FetchedAt);
        Assert.Single(_net.Screens);
        // The page, the order, the sector and the text change what is shown and not what is asked.
        await Read(reader, Query());
        await Read(reader, Query(page: 2, limit: 1));
        await Read(reader, Query(sortBy: "name", descending: false));
        await Read(reader, Query(search: "bbbb", sector: "Energia"));
        Assert.Equal(2, _net.Screens.Length);
        _clock.Now += TimeSpan.FromMinutes(15);
        Assert.NotEqual(first.FetchedAt, (await Read(reader, Query())).FetchedAt);
        Assert.Equal(3, _net.Screens.Length);
        // Each request is counted.
        Assert.Equal(3, _repo.Spend!.Sent);
    }

    [Fact]
    public async Task TwoReadersAtOnceShareTheRequestAndOneMayLeave()
    {
        _net.Rows = [Stock("AAAA3")];
        _net.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Reader();
        using var leaves = new CancellationTokenSource();
        var gone = reader.ReadAsync(Query(), leaves.Token);
        var stays = reader.ReadAsync(Query(page: 1, limit: 5), default);
        leaves.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        _net.Hold.SetResult();
        Assert.Equal(["AAAA3"], Symbols((await stays).Value!));
        Assert.Single(_net.Screens);
    }

    [Fact]
    public async Task ARestrictedIndicatorIsNullAndNeitherFiltersNorOrders()
    {
        _net.Rows = [Stock("KLBN11", roe: 0.5, pe: 3), Stock("AAAA3", roe: 0.2, pe: 9), Stock("BBAS3", roe: 0.3, pe: 5, ev: 2)];
        var reader = Reader();
        var all = await Read(reader, Query(sortBy: "roePct"));
        Assert.Equal(["BBAS3", "AAAA3", "KLBN11"], Symbols(all));
        Assert.True(all.Items[2].Metrics.TryGetValue("roePct", out var hidden) && hidden is null);
        Assert.Null(all.Items[2].Metrics["pl"]);
        Assert.Null(all.Items[0].Metrics["evEbitda"]);
        var filtered = await Read(reader, Query(ranges: ("pl", null, 10)));
        Assert.Equal(["AAAA3", "BBAS3"], Symbols(filtered));
        Assert.Equal(2, filtered.TotalCount);
    }

    [Fact]
    public async Task TheClassTheNameAndTheSectorComeFromTheCatalog()
    {
        _net.Tickers = [Listed("AAAA3", sector: "Energia", english: "Energy", name: "Ação Elétrica"), Listed("BBBB11", "unit", "Saúde"), Listed("CCCC3", "warrant"),
            Listed("DDDD3", active: false), Listed("EEEE3"), Listed("GGGG11", "fii", "Fundos")];
        _net.Rows = [Stock("AAAA3"), Stock("AAAA3F"), Stock("BBBB11", subType: null), Stock("CCCC3"), Stock("DDDD3"), Stock("EEEE3"), Stock("NEWW3", subType: null), Stock("NEWW1", subType: "warrant")];
        var reader = Reader();
        var all = await Read(reader, Query(sortBy: "symbol", descending: false));
        Assert.Equal(["AAAA3", "BBBB11", "EEEE3", "NEWW3"], Symbols(all));
        Assert.Equal(("Ação Elétrica", "Energia"), (all.Items[0].Name, all.Items[0].Sector));
        Assert.Equal(("Fonte NEWW3", null), (all.Items[3].Name, all.Items[3].Sector));
        Assert.Equal(["Energia", "Saúde"], all.Sectors);
        foreach (var sector in new[] { "energia", "Energy" }) Assert.Equal(["AAAA3"], Symbols(await Read(reader, Query(sector: sector))));
        // Every sector stays on offer, whatever the one chosen.
        Assert.Equal(["Energia", "Saúde"], (await Read(reader, Query(sector: "Saude"))).Sectors);
        Assert.Equal(["AAAA3"], Symbols(await Read(reader, Query(search: "acao ele"))));
        Assert.Equal(["BBBB11"], Symbols(await Read(reader, Query(search: "bbb"))));
        Assert.Empty((await Read(reader, Query(search: "--"))).Items);
        Assert.Single(_net.Screens);
    }

    [Fact]
    public async Task TheSectorOfARealEstateFundIsItsSegment()
    {
        // The catalog has no sector of B3 for any of them.
        _net.Tickers = [Listed("AAAA11", "fii"), Listed("BBBB11", "fii"), Listed("CCCC11", "fi-agro"), Listed("DDDD11", "fii")];
        _net.Rows = [Fund("AAAA11", "Logística", 1e6, 0.9), Fund("BBBB11", "Shoppings", 3e6), Fund("CCCC11", "Outros"), Fund("DDDD11")];
        var reader = Reader();
        var all = await Read(reader, Query(ScreenerMarket.RealEstateFunds));
        Assert.Equal(["BBBB11", "AAAA11", "DDDD11"], Symbols(all));
        Assert.Equal(["Logística", "Shoppings"], all.Sectors);
        var fund = all.Items[1];
        Assert.True(fund is { AssetClass: "FIIs", Sector: "Logística", ChangePct: null });
        Assert.Equal(new Dictionary<string, double?>
        {
            ["pvp"] = 0.9,
            ["dividendYieldPct"] = 9.5,
            ["lastDividend"] = 0.8,
            ["equityBn"] = 1.5,
            ["totalInvestors"] = 1000,
            ["dailyTradedValueMn"] = 1,
            ["change12mPct"] = -7
        }.OrderBy(m => m.Key), fund.Metrics.OrderBy(m => m.Key));
        Assert.Equal(["AAAA11"], Symbols(await Read(reader, Query(ScreenerMarket.RealEstateFunds, sector: "logistica"))));
    }

    [Fact]
    public async Task TheListedFundsAreAskedByKindAndTheKindIsTheSector()
    {
        _net.Tickers = [Listed("AAAA11", "fi-infra", name: "Infra Teste"), Listed("BBBB11", "fi-agro"), Listed("CCCC11", "fip"), Listed("EEEE11", "fii"), Listed("FFFF11", "etf")];
        _net.Kinds = new()
        {
            ["fiinfra"] = [Fund("AAAA11", traded: 1e6, nav: 0.9), Fund("EEEE11")],
            ["fiagro"] = [Fund("BBBB11", traded: 3e6), Fund("FFFF11")],
            ["fip"] = [Fund("CCCC11", traded: 2e6)],
            // Not in the catalog yet, and without a kind of its own: it is of the kind asked.
            ["fidc"] = [new { symbol = "DDDD11" }]
        };
        var reader = Reader();
        var all = await Read(reader, Query(ScreenerMarket.ListedFunds, ranges: ("dividendYieldPct", null, null)));
        Assert.Equal(["BBBB11", "CCCC11", "AAAA11", "DDDD11"], Symbols(all));
        Assert.All(all.Items, i => Assert.Equal("Fundos Listados", i.AssetClass));
        Assert.Equal(["FI-AGRO", "FIP", "FI-INFRA", "FIDC"], all.Items.Select(i => i.Sector));
        Assert.Equal(["FI-AGRO", "FI-INFRA", "FIDC", "FIP"], all.Sectors);
        Assert.Equal(ScreenerIndicators.RealEstateFunds.Order(), all.Items[0].Metrics.Keys.Order());
        Assert.True(all.Items[2] is { Name: "Infra Teste" } infra && infra.Metrics["pvp"] == 0.9 && infra.Metrics["dividendYieldPct"] == 9.5);
        Assert.Equal(["fiagro", "fidc", "fiinfra", "fip"], _net.Screens.Select(s => s.Split("assetType=")[1].Split('&')[0]).Order(StringComparer.Ordinal));
        Assert.All(_net.Screens, s => Assert.EndsWith("&sortBy=symbol&sortOrder=asc&page=1&limit=200", s));
        Assert.Equal(["AAAA11"], Symbols(await Read(reader, Query(ScreenerMarket.ListedFunds, sector: "FI-Infra"))));
        Assert.Equal(4, _net.Screens.Length);
        // The real estate funds are another question.
        _net.Kinds["fii"] = [Fund("EEEE11")];
        Assert.Equal(["EEEE11"], Symbols(await Read(reader, Query(ScreenerMarket.RealEstateFunds))));
        Assert.Equal(5, _net.Screens.Length);
    }

    [Fact]
    public async Task OneKindOfFundWithoutAnswerIsNotAShorterList()
    {
        _net.Kinds = new() { ["fiinfra"] = [Fund("AAAA11")] };
        _net.FailsKind = "fip";
        Assert.Equal(ReadingReasons.NotAvailable, (await Reader().ReadAsync(Query(ScreenerMarket.ListedFunds), default)).Reason);
    }

    [Fact]
    public async Task WhatIsMissingGoesLastInBothDirectionsAndTheFilterLeavesItOut()
    {
        _net.Rows = [Stock("AAAA3"), Stock("BBBB3", pe: 5), Stock("CCCC3", pe: -2), Stock("DDDD3", pe: 5)];
        var reader = Reader();
        Assert.Equal(["CCCC3", "BBBB3", "DDDD3", "AAAA3"], Symbols(await Read(reader, Query(sortBy: "pl", descending: false))));
        Assert.Equal(["BBBB3", "DDDD3", "CCCC3", "AAAA3"], Symbols(await Read(reader, Query(sortBy: "pl"))));
        Assert.DoesNotContain("AAAA3", Symbols(await Read(reader, Query(ranges: ("pl", -100, null)))));
    }

    [Fact]
    public async Task EveryPageOfTheProviderIsReadAndThePagesShownDoNotOverlap()
    {
        _net.Rows = [.. Enumerable.Range(0, 450).Select(i => Stock($"A{(char)('A' + i / 26 % 26)}{(char)('A' + i % 26)}A3", cap: i))];
        var reader = Reader();
        var seen = new List<string>();
        for (var number = 1; ; number++)
        {
            var page = await Read(reader, Query(page: number, limit: 60));
            Assert.Equal((450, number, number < 8), (page.TotalCount, page.Page, page.HasMore));
            seen.AddRange(Symbols(page));
            if (!page.HasMore) break;
        }
        Assert.Equal(450, seen.Distinct().Count());
        Assert.Equal(3, _net.Screens.Length);
        Assert.True(await Read(reader, Query(page: 10_000, limit: 60)) is { Items.Count: 0, TotalCount: 450, HasMore: false });
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 2)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    public async Task AFailureIsNotAnEmptyListNorHalfOfOne(HttpStatusCode status, int failsFrom)
    {
        _net.Rows = [.. Enumerable.Range(0, 201).Select(i => Stock($"T{i:000}3"))];
        (_net.Status, _net.FailsFrom) = (status, failsFrom);
        var reader = Reader();
        var reading = await reader.ReadAsync(Query(), default);
        Assert.Equal((ReadingReasons.NotAvailable, null), (reading.Reason, reading.Value));
        if (status == HttpStatusCode.TooManyRequests) return;
        // The failure is not kept.
        (_net.Status, _net.FailsFrom) = (HttpStatusCode.OK, int.MaxValue);
        Assert.Equal(201, (await Read(reader, Query())).TotalCount);
    }

    [Fact]
    public async Task WithoutQuotaNothingLeaves()
    {
        _repo.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(1_000, 500_000, DateTimeOffset.UtcNow) };
        Assert.Equal(ReadingReasons.NotAvailable, (await Reader().ReadAsync(Query(), default)).Reason);
        Assert.Empty(_net.Screens);
    }

    [Fact]
    public async Task ARowWithoutItsBlocksIsShownWithNullsAndOneWithoutACodeIsNot()
    {
        _net.Body = """
            {"results":[{"symbol":"AAAA3"},{"symbol":"BBBB3","name":null,"quote":null,"metrics":null},{"symbol":null},null,{"symbol":"AAAA3"}],
            "pagination":{"page":1,"limit":200,"totalItems":5,"totalPages":1,"hasNextPage":false}}
            """;
        var page = await Read(Reader(), Query());
        Assert.Equal(["AAAA3", "BBBB3"], Symbols(page));
        Assert.All(page.Items, i => Assert.True(i is { Price: null, ChangePct: null, Sector: null } && i.Name == i.Symbol && i.Metrics.Values.All(v => v is null)));
        Assert.Empty(page.Sectors);
        _net.Body = "{\"results\":[],\"pagination\":{\"page\":1,\"limit\":200,\"totalItems\":0,\"totalPages\":0,\"hasNextPage\":false}}";
        Assert.True(await Read(Reader(), Query()) is { Items.Count: 0, TotalCount: 0 });
        _net.Body = "{\"results\":null}";
        Assert.Equal(ReadingReasons.NotAvailable, (await Reader().ReadAsync(Query(), default)).Reason);
    }
}
