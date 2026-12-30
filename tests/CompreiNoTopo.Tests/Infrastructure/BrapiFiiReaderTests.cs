using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// What one real estate fund shows, from the recorded answers of the provider. The portfolio of the fund of paper
// and the answers about a fund without buildings are synthetic.
public sealed class BrapiFiiReaderTests : IDisposable
{
    private const string Indicators = "fii/indicators", Months = "fii/indicators/history", Buildings = "fii/properties",
        Quarters = "fii/properties/history", Portfolio = "fii/portfolio";
    private const string PaperPortfolio = """
        {"fiis":[{"symbol":"MXRF11","referenceDate":"2026-09-30","allocations":[{"assetClass":"cri","count":3,"value":3000000000},
        {"assetClass":"fii","count":2,"value":1000000000},{"assetClass":"real_estate","count":18,"value":null}]}]}
        """;

    private readonly List<MemoryCache> _caches = [];
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly Clock _clock = new();
    private readonly Net _net = new();
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// A route without an answer is a 404, as the provider gives for a fund it does not know.
    private sealed class Net : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Dictionary<string, string> Answers { get; } = [];
        public HashSet<string> Down { get; } = [];
        public string? Kind { get; set; } = "fii";
        /// The requests the provider counts.
        public string[] Asked { get { lock (_asked) return [.. _asked.Order(StringComparer.Ordinal)]; } }
        public void Forget() { lock (_asked) _asked.Clear(); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath["/api/v2/".Length..];
            if (route == "tickers/renames") return Json("{\"results\":[]}");
            if (route == "tickers")
                return Kind is null ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)) : Json(JsonSerializer.Serialize(new
                {
                    results = new[] { "HGLG11", "MXRF11", "TEST11" }.Select(symbol => new { symbol, name = "Listed " + symbol, subType = Kind }),
                    pagination = new { page = 1, limit = 2000, totalItems = 3, totalPages = 1, hasNextPage = false }
                }));
            lock (_asked) _asked.Add(request.RequestUri.PathAndQuery["/api/v2/".Length..]);
            if (Down.Contains(route)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            return Answers.TryGetValue(route, out var body) ? Json(body) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    /// Each call is a new process: only the repository is shared.
    private BrapiFiiReader Instance()
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1000 });
        _caches.Add(cache);
        var client = new BrapiClient(new StubHttpClientFactory(_net), new(cache, _repo), () => "test-key");
        return new(client, new(client, _repo, clock: _clock), cache, _repo, clock: _clock);
    }

    private void Brick()
    {
        // The indicators recorded are of another fund: here they only fill the block.
        _net.Answers[Indicators] = Recorded("fii-indicators.MXRF11");
        _net.Answers[Months] = Recorded("fii-indicators-history.MXRF11");
        _net.Answers[Buildings] = Recorded("fii-properties.HGLG11");
        _net.Answers[Quarters] = Recorded("fii-properties-history.HGLG11");
        _net.Answers[Portfolio] = Recorded("fii-portfolio.HGLG11");
    }

    private void Paper()
    {
        _net.Answers[Indicators] = Recorded("fii-indicators.MXRF11");
        _net.Answers[Months] = Recorded("fii-indicators-history.MXRF11");
        _net.Answers[Portfolio] = PaperPortfolio;
    }

    private static FiiReading Read(SourceReading<FiiReading> reading)
    {
        Assert.Null(reading.Reason);
        return reading.Value!;
    }

    [Fact]
    public async Task AFundOfBricksHasItsVacancyAndItsBuildingsByShareOfTheRevenue()
    {
        Brick();
        var fund = Read(await Instance().ReadAsync("HGLG11", default));

        Assert.Equal(("HGLG11", "brapi", "2026-12-30T15:00:00.0000000Z"), (fund.Ticker, fund.Source, fund.FetchedAt));
        Assert.Empty(fund.Reasons);
        Assert.True(fund.Vacancy is { ReferenceDate: "2026-09-30", PropertyCount: 36, TotalAreaM2: > 2_031_742 and < 2_031_743 });
        Assert.Equal(2.453983, fund.Vacancy.VacancyPct!.Value, 6);
        Assert.Equal(2.898056, fund.Vacancy.AverageVacancyPct!.Value, 6);
        Assert.Equal(36, fund.Properties.Count);
        Assert.Equal(fund.Properties.OrderByDescending(p => p.RevenueSharePct), fund.Properties);
        Assert.True(fund.Properties[0] is { Name: "DCB", PropertyClass: "Imóveis para renda acabados", AreaM2: 90484.02, VacancyPct: 0, DelinquencyPct: 0 });
        Assert.Equal(5.43024, fund.Properties[0].RevenueSharePct!.Value, 5);
        Assert.Equal(13.53, fund.Properties.Single(p => p.Name == "DCR").VacancyPct!.Value, 6);

        Assert.Equal(11, fund.VacancyHistory.Count);
        Assert.Equal(("2024-03-28", "2026-09-30"), (fund.VacancyHistory[0].ReferenceDate, fund.VacancyHistory[^1].ReferenceDate));
        Assert.Equal(9.222757, fund.VacancyHistory[0].VacancyPct!.Value, 6);

        // The buildings come counted and without a value: the shares are of what has one.
        Assert.Equal("2026-09-30", fund.Allocations!.ReferenceDate);
        Assert.True(fund.Allocations.Items.Single(a => a.AssetClass == "real_estate") is { ValueBn: null, SharePct: null });
        Assert.Equal(1.0516918154, fund.Allocations.Items.Single(a => a.AssetClass == "real_estate_company").ValueBn!.Value, 10);
        Assert.Equal(100, fund.Allocations.Items.Sum(a => a.SharePct ?? 0), 4);
    }

    [Fact]
    public async Task TheIndicatorsAreInTheUnitsOfTheContractAndTheMonthsOldestFirst()
    {
        Paper();
        var fund = Read(await Instance().ReadAsync("mxrf11.SA", default));

        Assert.True(fund is { Ticker: "MXRF11", Name: "FII MAXI RENDA RL", Cnpj: "97521225000125", SegmentType: "papel", Segment: "Logística", ManagementType: "Ativa" });
        Assert.True(fund.Indicators is { AsOfDate: "2026-11-01", Price: 8.92, NavPerShare: 9.294155, Pvp: 0.95974296, TotalInvestors: 1636540 });
        Assert.Equal(13.284753, fund.Indicators.DividendYield12mPct!.Value, 6);
        Assert.Equal(1.065022, fund.Indicators.DividendYield1mPct!.Value, 6);
        Assert.Equal(5.27170328517, fund.Indicators.EquityBn!.Value, 10);

        Assert.Equal(11, fund.History.Count);
        Assert.Equal(("2026-01-01", "2026-11-01"), (fund.History[0].ReferenceDate, fund.History[^1].ReferenceDate));
        Assert.Equal(fund.History.OrderBy(m => m.ReferenceDate, StringComparer.Ordinal), fund.History);
        Assert.True(fund.History[^1] is { Pvp: 0.9640468, DividendYield12mPct: 13.28125, NavPerShare: 9.294155, TotalInvestors: 1636540 });

        Assert.Equal(["fii/indicators/history?symbols=MXRF11&startDate=2022-01-01", "fii/indicators?symbols=MXRF11",
            "fii/portfolio?symbols=MXRF11&include=allocations", "fii/properties/history?symbols=MXRF11&startDate=2022-01-01",
            "fii/properties?symbols=MXRF11"], _net.Asked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"fiis":[]}""")]
    [InlineData("""{"fiis":[{"symbol":"MXRF11","referenceDate":"2026-09-30","summary":{"count":0,"totalArea":null,"vacancyRate":null},"properties":[]}]}""")]
    public async Task AFundOfPaperHasNoVacancyAndSaysWhy(string? buildings)
    {
        Paper();
        if (buildings is not null) _net.Answers[Buildings] = buildings;
        var fund = Read(await Instance().ReadAsync("MXRF11", default));
        Assert.Null(fund.Vacancy);
        Assert.Equal([ReadingReasons.NoProperties], fund.Reasons);
        Assert.Empty(fund.Properties);
        Assert.NotNull(fund.Indicators);
        Assert.Equal([75, 25, null], fund.Allocations!.Items.Select(a => a.SharePct));
    }

    [Fact]
    public async Task BuildingsWithoutARateAreNotAFundWithoutBuildings()
    {
        Paper();
        _net.Answers[Buildings] = Recorded("fii-properties.MXRF11");
        var fund = Read(await Instance().ReadAsync("MXRF11", default));
        Assert.True(fund.Vacancy is { ReferenceDate: "2026-09-30", PropertyCount: 18, VacancyPct: null, AverageVacancyPct: null });
        Assert.Empty(fund.Reasons);
        Assert.Equal(18, fund.Properties.Count);
        Assert.All(fund.Properties, p => Assert.True(p is { VacancyPct: null, DelinquencyPct: null, RevenueSharePct: null }));
    }

    [Fact]
    public async Task WhatTheSourceLeavesNullStaysNullAndTheListsAreCut()
    {
        _net.Answers[Indicators] = """{"fiis":[{"symbol":"TEST11","name":null,"asOfDate":null,"price":null,"dividendYield12m":0}]}""";
        _net.Answers[Months] = JsonSerializer.Serialize(new
        {
            history = Enumerable.Range(0, 70).Select(i => new { symbol = "TEST11", referenceDate = new DateOnly(2026, 11, 1).AddMonths(-i).ToString("yyyy-MM-dd") })
                .Append(new { symbol = "TEST11", referenceDate = "" })
        });
        _net.Answers[Buildings] = JsonSerializer.Serialize(new
        {
            fiis = new[] { new { symbol = "TEST11", referenceDate = "2026-09-30", properties = Enumerable.Range(0, 60).Select(i =>
                new { name = i == 59 ? null : $"P{i}", confidential = i == 59, revenueShare = i == 0 ? null : (double?)i / 10000 }) } }
        });
        var fund = Read(await Instance().ReadAsync("TEST11", default));
        Assert.Equal("Listed TEST11", fund.Name);
        Assert.True(fund.Indicators is { AsOfDate: null, Price: null, NavPerShare: null, Pvp: null, DividendYield12mPct: 0, DividendYield1mPct: null, TotalInvestors: null, EquityBn: null });
        Assert.Equal((60, "2021-12-01", "2026-11-01"), (fund.History.Count, fund.History[0].ReferenceDate, fund.History[^1].ReferenceDate));
        Assert.All(fund.History, m => Assert.True(m is { Pvp: null, DividendYield12mPct: null, NavPerShare: null, TotalInvestors: null }));
        // The largest come first and the one without a share is the one left out.
        Assert.Equal((50, "Imóvel confidencial"), (fund.Properties.Count, fund.Properties[0].Name));
        Assert.DoesNotContain(fund.Properties, p => p.Name == "P0");
        Assert.True(fund.Vacancy is { PropertyCount: 60, TotalAreaM2: null, VacancyPct: null });
        Assert.Null(fund.Allocations);
        Assert.Equal([ReadingReasons.NotAvailable], fund.Reasons);
    }

    [Theory]
    [InlineData("stock")]
    [InlineData("etf")]
    [InlineData("fi-infra")]
    [InlineData("fi-agro")]
    public async Task WhatIsNotARealEstateFundIsToldWithoutSpendingTheQuota(string kind)
    {
        _net.Kind = kind;
        var reading = await Instance().ReadAsync("TEST11", default);
        Assert.Equal((null, ReadingReasons.NotApplicable), (reading.Value, reading.Reason));
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task WithoutTheCatalogTheProviderSaysIfItKnowsTheFund()
    {
        _net.Kind = null;
        Paper();
        var reader = Instance();
        Assert.NotNull(Read(await reader.ReadAsync("MXRF11", default)).Indicators);
        _net.Answers.Clear();
        _net.Forget();
        // Nobody said what it is: it is not declared to be another class. The answer is kept.
        Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadAsync("TEST12", default)).Reason);
        Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadAsync("TEST12", default)).Reason);
        Assert.Equal(5, _net.Asked.Length);
        Assert.Null(await _repo.GetSharedListAsync("fii-TEST12", default));
    }

    [Fact]
    public async Task TheSecondReadingOfTheDayAsksNobody()
    {
        Brick();
        var reader = Instance();
        var first = Read(await reader.ReadAsync("HGLG11", default));
        Assert.Equal(5, _net.Asked.Length);
        _net.Forget();
        _clock.Now += TimeSpan.FromHours(8);
        // In this process and in another one.
        foreach (var other in new[] { reader, Instance() })
            Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(Read(await other.ReadAsync("HGLG11", default))));
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task ReadersAtTheSameTimeAskOnce()
    {
        Brick();
        var reader = Instance();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => reader.ReadAsync("HGLG11", default))));
        Assert.Equal(5, _net.Asked.Length);
    }

    [Fact]
    public async Task TheIndicatorsAreOfTheDayAndTheFilingsOfTheWeek()
    {
        Brick();
        var reader = Instance();
        await reader.ReadAsync("HGLG11", default);
        _net.Forget();
        _clock.Now += TimeSpan.FromHours(25);
        Assert.StartsWith("2026-12-31T16", Read(await reader.ReadAsync("HGLG11", default)).FetchedAt, StringComparison.Ordinal);
        Assert.All(_net.Asked, r => Assert.StartsWith("fii/indicators", r, StringComparison.Ordinal));
        Assert.Equal(2, _net.Asked.Length);
        _net.Forget();
        _clock.Now += TimeSpan.FromDays(7);
        await reader.ReadAsync("HGLG11", default);
        Assert.Equal(5, _net.Asked.Length);
    }

    [Fact]
    public async Task WhenTheSourceFailsTheStoredReadingKeepsItsDate()
    {
        Brick();
        var first = Read(await Instance().ReadAsync("HGLG11", default));
        _clock.Now += TimeSpan.FromDays(8);
        _net.Down.UnionWith([Indicators, Months, Buildings, Quarters, Portfolio]);
        _net.Forget();
        var reader = Instance();
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(Read(await reader.ReadAsync("HGLG11", default))));
        var asked = _net.Asked.Length;
        await reader.ReadAsync("HGLG11", default);
        Assert.Equal(asked, _net.Asked.Length); // not again at once
        _net.Down.Clear();
        _clock.Now += TimeSpan.FromMinutes(6);
        Assert.NotEqual(first.FetchedAt, Read(await reader.ReadAsync("HGLG11", default)).FetchedAt);
    }

    [Fact]
    public async Task ABlockThatFailedIsMissingAndIsAskedAloneLater()
    {
        Brick();
        _net.Down.Add(Buildings);
        var reader = Instance();
        var fund = Read(await reader.ReadAsync("HGLG11", default));
        // A failure is not a fund without buildings.
        Assert.Equal([ReadingReasons.NotAvailable], fund.Reasons);
        Assert.Null(fund.Vacancy);
        Assert.NotNull(fund.Indicators);
        _net.Down.Clear();
        _net.Forget();
        _clock.Now += TimeSpan.FromMinutes(6);
        fund = Read(await reader.ReadAsync("HGLG11", default));
        Assert.Equal(["fii/properties?symbols=HGLG11"], _net.Asked);
        Assert.Empty(fund.Reasons);
        Assert.NotNull(fund.Vacancy);
    }

    [Fact]
    public async Task NearTheEndOfTheQuotaOnlyWhatIsStoredIsServed()
    {
        Brick();
        var first = Read(await Instance().ReadAsync("HGLG11", default));
        _clock.Now += TimeSpan.FromDays(8);
        _net.Forget();
        _repo.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(45_000, 500_000, DateTimeOffset.UtcNow) };
        Assert.Equal(first.FetchedAt, Read(await Instance().ReadAsync("HGLG11", default)).FetchedAt);
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance().ReadAsync("MXRF11", default)).Reason);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task TheRouteAnswersWithTheReader()
    {
        Brick();
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => "test-key"));
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _net));
            });
        });
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/market/fii/HGLG11")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        foreach (var prefix in new[] { "/api/v1/market", "/api/market" })
        {
            var fund = JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync(prefix + "/fii/hglg11.SA"));
            Assert.Equal(36, fund.GetProperty("vacancy").GetProperty("propertyCount").GetInt32());
        }
    }
}
