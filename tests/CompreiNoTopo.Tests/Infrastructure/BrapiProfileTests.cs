using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The facts of the company come from three routes of brapi and are kept for a day; the logo comes from the catalog.
public sealed class BrapiProfileTests : IDisposable
{
    private readonly List<MemoryCache> _caches = [];
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Row(string ticker, string data) => $"{{\"results\":[{{\"requestedSymbol\":\"{ticker}\",\"symbol\":\"{ticker}\",\"changed\":false,\"data\":{data}}}]}}";

    private const string Statistics = "{\"trailingPE\":7.5,\"priceToBook\":1.5,\"earningsPerShare\":2,\"bookValue\":10,\"marketCap\":2000000000,\"dividendYield\":0.0825}";

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = [];
        public string? Chart { get; set; }
        public string[] Company { get { lock (_asked) return [.. _asked.Where(a => a is "profile" or "statistics" or "financial-data").Order()]; } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "brapi.dev")
                return Task.FromResult(Chart is not null && uri.Host.Contains("yahoo", StringComparison.Ordinal) ? Json(Chart) : new(HttpStatusCode.BadGateway));
            lock (_asked) _asked.Add(uri.Segments[^1]);
            return Task.FromResult(Routes.TryGetValue(uri.Segments[^1], out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static Net Company(string ticker, string subType = "stock") => new()
    {
        Routes =
        {
            ["tickers"] = () => Json($"{{\"results\":[{{\"symbol\":\"{ticker}\",\"name\":\"Nome do catálogo\",\"subType\":\"{subType}\",\"isActive\":true," +
                "\"quote\":{\"lastPrice\":20,\"changePercent\":1.5,\"volume\":900,\"marketCap\":3000000000}}],\"pagination\":{\"page\":1,\"limit\":2000,\"totalItems\":1,\"totalPages\":1,\"hasNextPage\":false}}"),
            ["profile"] = () => Json(Row(ticker, "{\"name\":\"Empresa\",\"sector\":\"Energia\",\"b3Classification\":{\"sector\":\"Utilidade Pública\"}}")),
            ["statistics"] = () => Json(Row(ticker, Statistics)),
            ["financial-data"] = () => Json(Row(ticker, "{\"returnOnEquity\":0.18}"))
        }
    };

    private MarketProxyService Instance(Net net, InMemorySharedMarketRepository? repo = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => "test-key", brapiDailyBudget: () => "100", brapiQuoteBudget: () => "50");
    }

    private static string DailyChart()
    {
        // Ten weeks of closes, the last one today.
        var days = Enumerable.Range(0, 70).Select(i => DateTimeOffset.UtcNow.Date.AddHours(13).AddDays(i - 69)).ToArray();
        var closes = days.Select((_, i) => 20d + i / 10d).ToArray();
        return JsonSerializer.Serialize(new
        {
            chart = new
            {
                result = new[] { new {
                    meta = new { currency = "BRL", symbol = "TEST3.SA", regularMarketPrice = 27d, previousClose = 25d },
                    timestamp = days.Select(d => new DateTimeOffset(d, TimeSpan.Zero).ToUnixTimeSeconds()),
                    indicators = new { quote = new[] { new { open = closes, high = closes.Select(c => c + 1), low = closes.Select(c => c - 1), close = closes, volume = closes.Select(_ => 700) } } } } }
            }
        });
    }

    [Fact]
    public async Task TheThreeRoutesFillTheFundamentalsInTheUnitsOfTheContract()
    {
        var net = Company("TEST3");
        net.Chart = DailyChart();
        var repo = new InMemorySharedMarketRepository();
        var profile = (await Instance(net, repo).GetDynamicAssetProfileAsync("TEST3", default))!;
        Assert.Equal(("Empresa", "Utilidade Pública", "Ações BR", "B3", "BRL"), (profile.Name, profile.Sector, profile.AssetClass, profile.Exchange, profile.Currency));
        var f = profile.Fundamentals;
        Assert.Equal((7.5, 1.5, 2d, 10d, 2d), (f.Pl, f.Pvp, f.Lpa, f.Vpa, f.ValorMercadoBi));
        Assert.Equal((18d, 8.25), (f.RoePct, f.DividendYieldPct));
        Assert.Equal((27d, 8d), (profile.Price, profile.ChangePct));
        Assert.Equal((27.9, 19d), (profile.FiftyTwoWeekHigh, profile.FiftyTwoWeekLow));
        Assert.InRange(profile.Sparkline.Count, 10, 11);
        Assert.Equal(26.9, profile.Sparkline[^1]);
        Assert.Equal(("hybrid", true), (profile.Source, profile.BrapiEnhanced));
        Assert.Equal(["financial-data", "profile", "statistics"], net.Company);

        // Another process reads the answer of the day, and only the three were counted for it.
        Assert.Equal(18, (await Instance(net, repo).GetDynamicAssetProfileAsync("TEST3", default))!.Fundamentals.RoePct);
        Assert.Equal(3, net.Company.Length);
        Assert.NotNull(repo.Peek("TEST3")!.Sources!["brapiProfile"].AnsweredAt);
    }

    [Fact]
    public async Task TheRecordedAnswersFillAProfile()
    {
        var net = Company("PETR4");
        foreach (var route in new[] { "profile", "statistics", "financial-data" }) net.Routes[route] = () => Json(Recorded($"stocks-{route}.PETR4"));
        var profile = (await Instance(net).GetDynamicAssetProfileAsync("PETR4", default))!;
        Assert.Equal(("PETROBRAS", "Petróleo, Gás e Biocombustíveis"), (profile.Name, profile.Sector));
        Assert.Equal((3.87, 1.08, 10.89, 39.16, 542.74), (profile.Fundamentals.Pl, profile.Fundamentals.Pvp, profile.Fundamentals.Lpa,
            profile.Fundamentals.Vpa, profile.Fundamentals.ValorMercadoBi));
        Assert.Equal((27.82, 12.25), (profile.Fundamentals.RoePct, profile.Fundamentals.DividendYieldPct));
    }

    [Fact]
    public async Task ANullOfTheSourceIsNullAndNeverZero()
    {
        var net = Company("TEST3");
        net.Routes["statistics"] = () => Json(Row("TEST3", "{\"trailingPE\":null,\"priceToBook\":null}"));
        net.Routes["financial-data"] = () => Json(Row("TEST3", "{\"returnOnEquity\":null}"));
        var f = (await Instance(net).GetDynamicAssetProfileAsync("TEST3", default))!.Fundamentals;
        Assert.Equal((null, null, null, null, null, null), (f.Pl, f.Pvp, f.Lpa, f.Vpa, f.RoePct, f.DividendYieldPct));
        Assert.Equal(3, f.ValorMercadoBi); // the catalog of the same provider has it
    }

    [Fact]
    public async Task ARestrictedIndicatorStaysHidden()
    {
        Assert.True(OfficialIndicators.Restricted("KLBN11", "pl"));
        var f = (await Instance(Company("KLBN11", "unit")).GetDynamicAssetProfileAsync("KLBN11", default))!.Fundamentals;
        Assert.Equal((null, null, null), (f.Pl, f.Lpa, f.RoePct));
        Assert.Equal((1.5, 10d), (f.Pvp, f.Vpa));
    }

    [Theory]
    [InlineData("fii", "FIIs")]
    [InlineData("etf", "ETFs")]
    [InlineData("bdr", "BDRs")]
    [InlineData("fi-infra", "Previdência / Outros")]
    public async Task NothingIsSpentOnWhatTheProviderHasOnlyForCompanies(string subType, string assetClass)
    {
        var net = Company("TEST11", subType);
        var profile = (await Instance(net).GetDynamicAssetProfileAsync("TEST11", default))!;
        Assert.Equal((assetClass, 20d, "Nome do catálogo"), (profile.AssetClass, profile.Price, profile.Name));
        Assert.Empty(net.Company);
    }

    [Fact]
    public async Task APartThatFailedKeepsWhatWasKnownAndIsAskedAgainAfterAnHour()
    {
        var net = Company("TEST3");
        net.Routes["financial-data"] = () => new(HttpStatusCode.BadGateway);
        var repo = new InMemorySharedMarketRepository();
        void Seed(double hours, double? failed = null) => repo.Seed(new("TEST3", [], null, null, null, null)
        {
            // As the older route stored it.
            Sources = new Dictionary<string, SourceCollection>
            {
                ["brapiProfile"] = new(DateTimeOffset.UtcNow.AddHours(-hours).ToString("O"), failed is { } f ? DateTimeOffset.UtcNow.AddHours(-f).ToString("O") : null,
                    "{\"regularMarketPrice\":9,\"priceEarnings\":6.5,\"financialData\":{\"returnOnEquity\":0.1}}")
            }
        });
        async Task<(double?, double?)> Read()
        {
            var f = (await Instance(net, repo).GetDynamicAssetProfileAsync("TEST3", default))!.Fundamentals;
            return (f.Pl, f.RoePct);
        }
        Seed(23);
        Assert.Equal((6.5, 10), await Read());
        Assert.Empty(net.Company);
        Seed(25, 0.5);
        Assert.Equal((6.5, 10), await Read());
        Assert.Empty(net.Company);
        Seed(25);
        Assert.Equal((7.5, 10), await Read());
        Assert.Equal((7.5, 10), await Read());
        Assert.Equal(3, net.Company.Length);
        Assert.NotNull(repo.Peek("TEST3")!.Sources!["brapiProfile"].FailedAt);
    }

    [Fact]
    public async Task ARefusalOfOurOwnIsNotAFailureOfTheSource()
    {
        var net = Company("TEST3");
        var repo = new InMemorySharedMarketRepository
        { Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 1, 1) { Month = new(1, 500_000, DateTimeOffset.UtcNow) } };
        var profile = (await Instance(net, repo).GetDynamicAssetProfileAsync("TEST3", default))!;
        Assert.Equal((20d, null, false), (profile.Price, profile.Fundamentals.Pl, profile.BrapiEnhanced));
        Assert.StartsWith(DateTime.UtcNow.ToString("yyyy-MM-dd"), profile.FetchedAt);
        Assert.Empty(net.Company);
        Assert.Null(repo.Peek("TEST3")?.Sources?.GetValueOrDefault("brapiProfile"));
    }

    private sealed class Artwork : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("<svg xmlns='http://www.w3.org/2000/svg' width='50' height='50'><circle cx='20' cy='20' r='10'/></svg>", Encoding.UTF8, "image/svg+xml") });
        }
    }

    [Theory]
    [InlineData("https://icons.brapi.dev/icons/OTHER.svg", "https://icons.brapi.dev/icons/OTHER.svg")]
    [InlineData("https://elsewhere.example/TEST3.svg", "https://icons.brapi.dev/icons/TEST3.svg")]
    [InlineData(null, "https://icons.brapi.dev/icons/TEST3.svg")]
    public async Task TheLogoOfTheCatalogGoesFirstWhenItsHostIsAllowed(string? logo, string expected)
    {
        var repo = new InMemorySharedMarketRepository();
        await repo.SaveSharedListAsync("tickers", new(DateTimeOffset.UtcNow.AddDays(-3), [JsonSerializer.Serialize(new[]
            { new CatalogTicker("TEST3", "Teste", null, "stock", null, null, null, logo, true, null, null, null, null) })]), default);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var net = new Artwork();
        var http = new StubHttpClientFactory(net);
        var service = new NewsAndLogoService(http, cache, new BrapiCatalog(new(http, new(cache, repo), () => null), repo));
        Assert.NotNull((await service.GetLogoAsync("TEST3", default)).Body);
        // The list is old and still nothing but the image is asked.
        Assert.Equal(expected, Assert.Single(net.Asked).AbsoluteUri);
    }
}
