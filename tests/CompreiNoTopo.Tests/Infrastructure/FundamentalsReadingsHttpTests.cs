using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The contract of the readings of company, fund, screener and exposure: what is refused, what reaches the reader
// and the form of each answer. What fills them has tests of its own.
public sealed class FundamentalsReadingsHttpTests
{
    private const string At = "2026-12-30T12:00:00.0000000Z";

    private sealed class Asked : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// With a key, so that a request to the provider would leave.
    private static WebApplicationFactory<Program> Host(Action<IServiceCollection>? configure = null, Asked? asked = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.UseSetting("Security:AdminEmails", "admin@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => "test-key"));
                configure?.Invoke(services);
                var handler = asked ?? new Asked();
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => handler));
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, bool admin = false)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            AdminDividendHttpTests.MintToken(admin ? "admin@test.com" : "user@test.com", admin));
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response, HttpStatusCode status)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static string[] Fields(JsonElement item) => [.. item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static void Form(JsonElement item, params string[] fields) => Assert.Equal(fields.Order(StringComparer.Ordinal), Fields(item));

    /// Each route has a test of its own that calls this. Whoever fills the route removes that test, and only that one.
    private static async Task NotFilledYet(string route, bool admin = false)
    {
        var asked = new Asked();
        using var host = Host(asked: asked);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        if (admin)
        {
            using var investor = Client(host);
            Assert.Equal(HttpStatusCode.Forbidden, (await investor.GetAsync(route)).StatusCode);
        }
        using var client = Client(host, admin);
        var body = await Body(await client.GetAsync(route), HttpStatusCode.NotFound);
        Form(body, "reason", "error");
        Assert.Equal("not_available", body.GetProperty("reason").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.Equal(0, asked.Count);
    }

    private sealed class Readers : IFinancialStatementsReader, IRealEstateFundReader, IScreenerReader, IFundamentalsComparisonReader
    {
        public List<(string Ticker, StatementPeriod Period)> Statements { get; } = [];
        public List<ScreenerQuery> Screens { get; } = [];
        public SourceReading<CvmFinancialsPayload>? Refusal { get; init; }

        public Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct)
        {
            Statements.Add((ticker, period));
            return Task.FromResult(Refusal ?? new CvmFinancialsPayload(ticker, "Synthetic", null, "brapi", At,
                new(18, null, 10, 20, null, 1.2, null, null) { AsOf = "2026-09-30" },
                [new(2025, "4T25", null, 1, 2, 1.5, 0.5, null) { EndDate = "2025-12-31", FilingDate = null, Consolidation = "consolidated", EpsBrl = 0.25 }],
                [new(2025, 10, 1, 2, 1, 5) { EndDate = "2025-12-31", FilingDate = "2026-03-05", Consolidation = "consolidated" }],
                [new(2025, 1, null, -0.5, null) { EndDate = "2025-12-31", FilingDate = "2026-03-05", Consolidation = "consolidated" }], [])
            {
                Period = period == StatementPeriod.Annual ? "annual" : "quarterly",
                FetchedAt = At,
                ReferenceDate = "2025-12-31",
                Reasons = new() { ["roicPct"] = "financial_institution" }
            });
        }

        public Task<SourceReading<FiiReading>> ReadAsync(string ticker, CancellationToken ct) =>
            Task.FromResult<SourceReading<FiiReading>>(new FiiReading(ticker, "Synthetic", "00000000000000", "tijolo", "Logística", "Ativa", "brapi", At, [],
                new("2026-11-01", 100, 110, 0.91, 9, 0.7, 1000, 1.5), [new("2026-11-01", 0.91, 9, 110, 1000)],
                new("2026-09-30", 2.45, 2.9, 1, 1000), [new("2026-09-30", 2.45)], [new("Galpão", "Imóveis para renda acabados", 1000, 2.45, 0, 100)],
                new("2026-09-30", [new("real_estate", null, null)])));

        public Task<SourceReading<ScreenerReading>> ReadAsync(ScreenerQuery query, CancellationToken ct)
        {
            Screens.Add(query);
            return Task.FromResult<SourceReading<ScreenerReading>>(new ScreenerReading(
                [new("TEST3", "Synthetic", "Ações BR", "Energia", 10, 1.5, new Dictionary<string, double?> { ["roePct"] = 18, ["pl"] = null })],
                1, query.Page, false, ["Energia"], "brapi", At));
        }

        public Task<SourceReading<FundamentalsComparison>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<SourceReading<FundamentalsComparison>>(new FundamentalsComparison([new("pl", 10, 0.4, ["TEST3"], "2026-12-01", "2026-12-14")]));
    }

    private static WebApplicationFactory<Program> Filled(Readers readers) => Host(services =>
    {
        services.AddSingleton<IFinancialStatementsReader>(readers);
        services.AddSingleton<IRealEstateFundReader>(readers);
        services.AddSingleton<IScreenerReader>(readers);
        services.AddSingleton<IFundamentalsComparisonReader>(readers);
    });

    [Theory]
    [InlineData("/api/v1/market/financials/TEST3")]
    [InlineData("/api/market/financials/TEST3?period=quarterly")]
    [InlineData("/api/v1/intelligence/financials/TEST3")]
    public Task TheStatementsAreNotFilledYet(string route) => NotFilledYet(route);

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    [InlineData("/api/v1/intelligence")]
    public async Task StatementsKeepTheirFormAndGainThePeriod(string prefix)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        var annual = await Body(await client.GetAsync(prefix + "/financials/test3.SA"), HttpStatusCode.OK);
        var quarterly = await Body(await client.GetAsync(prefix + "/financials/TEST3?period=Quarterly"), HttpStatusCode.OK);
        Assert.Equal([("TEST3", StatementPeriod.Annual), ("TEST3", StatementPeriod.Quarterly)], readers.Statements);
        Assert.Equal(("annual", "quarterly"), (annual.GetProperty("period").GetString(), quarterly.GetProperty("period").GetString()));
        Form(annual, "ticker", "companyName", "cvmCode", "source", "updatedAt", "ratios", "incomes", "balances", "cashFlows", "documents",
            "method", "fiscalYear", "reasons", "revisions", "period", "fetchedAt", "referenceDate");
        Form(annual.GetProperty("ratios"), "roePct", "roicPct", "netMarginPct", "ebitdaMarginPct", "netDebtToEbitda", "currentLiquidity",
            "cagrRevenue5yPct", "cagrNetIncome5yPct", "asOf");
        Form(annual.GetProperty("incomes")[0], "year", "period", "revenueBn", "grossProfitBn", "ebitdaBn", "ebitBn", "netIncomeBn", "netMarginPct",
            "endDate", "filingDate", "consolidation", "epsBrl");
        Form(annual.GetProperty("balances")[0], "year", "totalAssetsBn", "cashAndEquivalentsBn", "grossDebtBn", "netDebtBn", "equityBn",
            "endDate", "filingDate", "consolidation");
        Form(annual.GetProperty("cashFlows")[0], "year", "operatingCfBn", "investingCfBn", "financingCfBn", "freeCashFlowBn",
            "endDate", "filingDate", "consolidation");
        // What the source left out is null in the answer, never zero.
        Assert.Equal(JsonValueKind.Null, annual.GetProperty("incomes")[0].GetProperty("revenueBn").ValueKind);
        Assert.Equal(JsonValueKind.Null, annual.GetProperty("cashFlows")[0].GetProperty("freeCashFlowBn").ValueKind);
    }

    [Theory]
    [InlineData("/api/v1/market/financials/TEST3?period=monthly")]
    [InlineData("/api/v1/market/financials/3")]
    [InlineData("/api/market/financials/BRK-B")]
    [InlineData("/api/v1/market/fii/3")]
    public async Task ARequestThatCannotBeReadIsRefusedBeforeTheReader(string route)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        var body = await Body(await client.GetAsync(route), HttpStatusCode.BadRequest);
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.Empty(readers.Statements);
    }

    [Fact]
    public async Task TheReaderSaysWhyAClassHasNoStatements()
    {
        using var host = Filled(new Readers { Refusal = new(ReadingReasons.NotApplicable) });
        using var client = Client(host);
        var body = await Body(await client.GetAsync("/api/v1/market/financials/TEST11"), HttpStatusCode.NotFound);
        Assert.Equal("not_applicable", body.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("/api/v1/market/fii/TEST11")]
    [InlineData("/api/market/fii/TEST11")]
    public Task TheFundIsNotFilledYet(string route) => NotFilledYet(route);

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task TheFundKeepsTheFormOfTheContract(string prefix)
    {
        using var host = Filled(new Readers());
        using var client = Client(host);
        var fund = await Body(await client.GetAsync(prefix + "/fii/test11"), HttpStatusCode.OK);
        Assert.Equal("TEST11", fund.GetProperty("ticker").GetString());
        Form(fund, "ticker", "name", "cnpj", "segmentType", "segment", "managementType", "source", "fetchedAt", "reasons",
            "indicators", "history", "vacancy", "vacancyHistory", "properties", "allocations");
        Form(fund.GetProperty("indicators"), "asOfDate", "price", "navPerShare", "pvp", "dividendYield12mPct", "dividendYield1mPct", "totalInvestors", "equityBn");
        Form(fund.GetProperty("history")[0], "referenceDate", "pvp", "dividendYield12mPct", "navPerShare", "totalInvestors");
        Form(fund.GetProperty("vacancy"), "referenceDate", "vacancyPct", "averageVacancyPct", "propertyCount", "totalAreaM2");
        Form(fund.GetProperty("vacancyHistory")[0], "referenceDate", "vacancyPct");
        Form(fund.GetProperty("properties")[0], "name", "propertyClass", "areaM2", "vacancyPct", "delinquencyPct", "revenueSharePct");
        Form(fund.GetProperty("allocations"), "referenceDate", "items");
        Form(fund.GetProperty("allocations").GetProperty("items")[0], "assetClass", "valueBn", "sharePct");
    }

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task TheScreenerReachesTheReaderInPercentagePoints(string prefix)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(prefix + "/screener?market=acoes")).StatusCode);
        using var client = Client(host);
        var page = await Body(await client.GetAsync(prefix +
            "/screener?market=ACOES&search=%20pet%3Cr%3E&sector=Energia&sortBy=roepct&sortOrder=asc&page=2&limit=500&roePctMin=15&plMax=12.5&PLMIN=-3"), HttpStatusCode.OK);
        var query = Assert.Single(readers.Screens);
        Assert.Equal((ScreenerMarket.Stocks, "petr", "Energia", "roePct", false, 2, 60),
            (query.Market, query.Search, query.Sector, query.SortBy, query.Descending, query.Page, query.Limit));
        Assert.Equal(new Dictionary<string, ScreenerRange> { ["roePct"] = new(15, null), ["pl"] = new(-3, 12.5) }, query.Ranges);
        Form(page, "items", "totalCount", "page", "hasMore", "sectors", "source", "fetchedAt");
        Form(page.GetProperty("items")[0], "symbol", "name", "assetClass", "sector", "price", "changePct", "metrics");
        var metrics = page.GetProperty("items")[0].GetProperty("metrics");
        Assert.Equal(18, metrics.GetProperty("roePct").GetDouble());
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("pl").ValueKind);
    }

    [Fact]
    public async Task WithoutChoicesTheScreenerShowsTheLargestFirst()
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        await Body(await client.GetAsync("/api/v1/market/screener?market=acoes"), HttpStatusCode.OK);
        await Body(await client.GetAsync("/api/v1/market/screener?market=fiis&page=0&limit=0"), HttpStatusCode.OK);
        Assert.Equal([(ScreenerMarket.Stocks, "marketCapBn", true, 1, 20), (ScreenerMarket.RealEstateFunds, "dailyTradedValueMn", true, 1, 1)],
            readers.Screens.Select(q => (q.Market, q.SortBy, q.Descending, q.Page, q.Limit)));
        Assert.All(readers.Screens, q => Assert.True(q is { Search: null, Sector: null, Ranges.Count: 0 }));
    }

    [Fact]
    public async Task TheListedFundsAreAMarketWithTheIndicatorsOfAFund()
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        await Body(await client.GetAsync("/api/v1/market/screener?market=fundos-listados&dividendYieldPctMin=10"), HttpStatusCode.OK);
        var query = Assert.Single(readers.Screens);
        Assert.Equal((ScreenerMarket.ListedFunds, "dailyTradedValueMn", new ScreenerRange(10, null)), (query.Market, query.SortBy, query.Ranges["dividendYieldPct"]));
        await Body(await client.GetAsync("/api/v1/market/screener?market=fundos-listados&plMax=10"), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("market=acoes&roicPctMin=10", "roicPctMin", "roePct")]
    [InlineData("market=acoes&lastDividendMin=1", "lastDividendMin", "netDebtToEbitda")]
    [InlineData("market=fiis&plMax=10", "plMax", "totalInvestors")]
    [InlineData("market=fiis&sortBy=vacancyPct", "sortBy", "change12mPct")]
    [InlineData("market=acoes&sortOrder=up", "sortOrder", "desc")]
    [InlineData("market=etfs", "market", "fiis")]
    [InlineData("market=etfs", "market", "fundos-listados")]
    [InlineData("roePctMin=10", "market", "acoes")]
    [InlineData("market=acoes&roePctMin=dez", "roePctMin", null)]
    [InlineData("market=acoes&roePctMin=NaN", "roePctMin", null)]
    [InlineData("market=acoes&roePctMin=20&roePctMax=10", "roePctMax", null)]
    public async Task TheScreenerRefusesWhatIsNotPublishedAndTellsWhatIs(string query, string parameter, string? accepted)
    {
        var readers = new Readers();
        using var host = Filled(readers);
        using var client = Client(host);
        var body = await Body(await client.GetAsync("/api/v1/market/screener?" + query), HttpStatusCode.BadRequest);
        Form(body, "error", "parameter", "accepted");
        Assert.Equal(parameter, body.GetProperty("parameter").GetString());
        if (accepted is null) Assert.Empty(body.GetProperty("accepted").EnumerateArray());
        else Assert.Contains(accepted, body.GetProperty("accepted").EnumerateArray().Select(k => k.GetString()));
        Assert.Empty(readers.Screens);
    }

    [Fact]
    public Task TheComparisonIsNotFilledYet() => NotFilledYet("/api/v1/admin/market/fundamentals/compare", admin: true);

    [Fact]
    public async Task TheComparisonIsPrivateAndByIndicator()
    {
        using var host = Filled(new Readers());
        using var client = Client(host, admin: true);
        using var response = await client.GetAsync("/api/v1/admin/market/fundamentals/compare");
        var body = await Body(response, HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
        Form(body, "indicators");
        Form(body.GetProperty("indicators")[0], "indicator", "compared", "medianDiffPct", "above5Pct", "since", "until");
    }

    private sealed class Exposure(Func<string, SourceReading<ExposureReading>> answer) : IPortfolioExposure
    {
        public Task<SourceReading<ExposureReading>> ExecuteAsync(string uid, CancellationToken ct) => Task.FromResult(answer(uid));
    }

    [Fact]
    public Task TheExposureIsNotFilledYet() => NotFilledYet("/api/v1/portfolio/exposure");

    [Fact]
    public async Task TheExposureIsOfTheHolderOfTheTokenInPercentagesOnly()
    {
        string? holder = null;
        using var host = Host(s => s.AddSingleton<IPortfolioExposure>(new Exposure(uid =>
        {
            holder = uid;
            return new ExposureReading("2026-12-30", At, 80, "brapi", [ReadingReasons.HoldingsUnavailable],
                [new("TEST3", "Synthetic", 11, 10, 1, ["TEST11"])], [new("Energia", 11)], [new("Brasil", 100)], [new("TEST11", null, false)]);
        })));
        using var client = Client(host);
        using var response = await client.GetAsync("/api/v1/portfolio/exposure");
        var body = await Body(response, HttpStatusCode.OK);
        Assert.False(string.IsNullOrEmpty(holder));
        Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
        Form(body, "asOf", "fetchedAt", "coveragePct", "source", "reasons", "companies", "sectors", "countries", "funds");
        Form(body.GetProperty("companies")[0], "symbol", "name", "weightPct", "directPct", "indirectPct", "via");
        Form(body.GetProperty("sectors")[0], "name", "weightPct");
        Form(body.GetProperty("countries")[0], "name", "weightPct");
        Form(body.GetProperty("funds")[0], "symbol", "referenceDate", "covered");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/portfolio/exposure?ownerId=someone-else")).StatusCode);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, HttpStatusCode.Conflict)]
    public async Task ThePortfolioThatCannotBeReadIsNotAnEmptyExposure(bool offline, HttpStatusCode status)
    {
        using var host = Host(s => s.AddSingleton<IPortfolioExposure>(new Exposure(_ =>
            throw (offline ? new FirestoreUnavailableException("offline") : new PortfolioConflictException("changed")))));
        using var client = Client(host);
        using var response = await client.GetAsync("/api/v1/portfolio/exposure");
        await Body(response, status);
        Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
    }
}
