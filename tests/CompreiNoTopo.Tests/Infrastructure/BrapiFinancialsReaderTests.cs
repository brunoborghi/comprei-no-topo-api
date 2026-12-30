using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The statements of a company, from the four routes of the provider to the form of the contract. The answers are the
// recorded ones; where a case has no recording, the rows are synthetic.
public sealed class BrapiFinancialsReaderTests : IDisposable
{
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly List<MemoryCache> _caches = [];
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private sealed class Net : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public Dictionary<string, string> Answers { get; } = [];
        public string? Refused { get; set; }
        public bool Down { get; set; }
        public long? Remaining { get; init; }
        public Uri[] Asked { get { lock (_asked) return [.. _asked]; } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath.Split('/')[^1];
            // The list of tickers is not counted. It is of another reader.
            if (route is "tickers" or "renames") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            lock (_asked) _asked.Add(request.RequestUri);
            if (Down || route == Refused) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            var response = Answers.TryGetValue(route, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (Remaining is { } left)
            {
                response.Headers.Add("RateLimit-Limit", "500000");
                response.Headers.Add("RateLimit-Remaining", $"{left}");
            }
            return Task.FromResult(response);
        }
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private static Net Company(string ticker, string suffix = "") => new()
    {
        Answers =
        {
            ["income-statement"] = Recorded($"stocks-income-statement.{ticker}{suffix}"),
            ["balance-sheet"] = Recorded($"stocks-balance-sheet.{ticker}{suffix}"),
            ["cash-flow"] = Recorded($"stocks-cash-flow.{ticker}{suffix}"),
            ["financial-data"] = Recorded($"stocks-financial-data.{ticker}.history{suffix}")
        }
    };

    private static string Rows(params object[] data) =>
        JsonSerializer.Serialize(new { results = new[] { new { requestedSymbol = "TEST3", symbol = "TEST3", changed = false, data } } });

    private static Net Synthetic(IEnumerable<object> incomes) => new()
    {
        Answers =
        {
            ["income-statement"] = Rows([.. incomes]),
            ["balance-sheet"] = Rows(new { type = "yearly", endDate = "2025-12-31", totalAssets = 9e9, cash = 1e9, loansAndFinancing = 2e9, shareholdersEquity = (double?)null, controllerShareholdersEquity = 4e9 }),
            ["cash-flow"] = Rows(new { type = "yearly", endDate = "2025-12-31", operatingCashFlow = 0, investmentCashFlow = -1e9 }),
            ["financial-data"] = Rows(new { type = "yearly", endDate = "2025-12-31", returnOnEquity = 0.1 })
        }
    };

    private static object Year(int year, double? revenue, double? profit = 1e9) =>
        new { type = "yearly", endDate = $"{year}-12-31", totalRevenue = revenue, netIncome = profit, ebit = 1e9 };

    /// Each call is a new process: only the repository is shared.
    private BrapiFinancialsReader Instance(Net net)
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1000 });
        _caches.Add(cache);
        var client = new BrapiClient(new StubHttpClientFactory(net), new(cache, _repo), () => "test-key");
        return new(client, new(client, _repo), cache, _repo);
    }

    private async Task<CvmFinancialsPayload> Read(Net net, string ticker, StatementPeriod period = StatementPeriod.Annual) =>
        (await Instance(net).ReadAsync(ticker, period, default)).Value!;

    private Task List(params object[] rows) => _repo.SaveSharedListAsync("tickers", new(DateTimeOffset.UtcNow, [JsonSerializer.Serialize(rows)]), default);

    private static CatalogTicker Listed(string symbol, string subType, string? sector = null) =>
        new(symbol, "Empresa Teste", null, subType, sector, null, null, null, true, null, null, null, null);

    [Fact]
    public async Task TenYearsComeOldestFirstInBillions()
    {
        var net = Company("PETR4");
        var report = await Read(net, "PETR4");
        Assert.True(report is { Ticker: "PETR4", Source: "brapi", Period: "annual", Method: "annual.v1", FiscalYear: 2025, ReferenceDate: "2025-12-31", Documents.Count: 0 });
        Assert.Equal(report.FetchedAt, report.UpdatedAt);
        Assert.Equal(Enumerable.Range(2016, 10), report.Incomes.Select(i => i.Year));
        Assert.Equal((10, 10), (report.Balances.Count, report.CashFlows.Count));
        Assert.Equal(new CvmIncomeRow(2025, "Anual", 497.549, 236.998, 230.016, 145.628, 110.605, 22.23)
        { EndDate = "2025-12-31", FilingDate = "2026-03-05", Consolidation = "consolidated", EpsBrl = 8.54 }, report.Incomes[^1]);
        var balance = report.Balances[^1];
        Assert.Equal((1223.389, 50.608, 384.025, 417.587), (balance.TotalAssetsBn, balance.CashAndEquivalentsBn, balance.GrossDebtBn, balance.EquityBn));
        Assert.Equal(333.417, balance.NetDebtBn!.Value, 6);
        Assert.Equal(new CvmCashFlowRow(2025, 200.333, -86.114, -97.122, 114.219)
        { EndDate = "2025-12-31", FilingDate = "2026-03-05", Consolidation = "consolidated" }, report.CashFlows[^1]);
        // 272.069 in 2020 and 497.549 in 2025; 6.246 and 110.605.
        Assert.Equal(new CvmRatios(26.49, 12.8, 22.23, 46.23, 1.45, 0.71, 12.83, 77.68) { AsOf = "2025-12-31" }, report.Ratios);
        Assert.Empty(report.Reasons!);
        Assert.Equal(4, net.Asked.Length);
        Assert.All(net.Asked, u => Assert.Contains("symbols=PETR4", u.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AQuarterIsIsolatedAndTheRatiosAreOfTwelveMonths()
    {
        var net = Company("PETR4", ".quarterly");
        var report = await Read(net, "PETR4", StatementPeriod.Quarterly);
        Assert.True(report is { Period: "quarterly", Method: "quarterly.v1", FiscalYear: null, ReferenceDate: "2026-09-30" });
        var third = report.Incomes.Single(i => i.EndDate == "2025-09-30");
        // The year until September was 370.178.
        Assert.Equal((2025, "3T25", 127.906, 2.54), (third.Year, third.Period, third.RevenueBn, third.EpsBrl));
        Assert.Equal(497.549, report.Incomes.Where(i => i.Year == 2025).Sum(i => i.RevenueBn!.Value), 6);
        // Not published for the last quarter alone.
        Assert.Null(report.Incomes.Single(i => i.Period == "4T25").EpsBrl);
        Assert.Equal((27.82, "2026-09-30"), (report.Ratios.RoePct, report.Ratios.AsOf));
        Assert.Null(report.Ratios.CagrRevenue5yPct);
        Assert.Equal("six_consecutive_years_required", report.Reasons!["cagrRevenue5yPct"]);
        Assert.All(net.Asked, u => Assert.Contains("period=quarterly", u.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyTheLastTwelveQuartersAreShown()
    {
        var net = Synthetic(Enumerable.Range(0, 15).Select(i => new DateOnly(2026, 9, 30).AddMonths(-3 * i))
            .Select(d => (object)new { type = "quarterly", endDate = $"{d:yyyy-MM-dd}", totalRevenue = 1e9 }));
        var incomes = (await Read(net, "TEST3", StatementPeriod.Quarterly)).Incomes;
        Assert.Equal((12, "4T23", "3T26"), (incomes.Count, incomes[0].Period, incomes[^1].Period));
    }

    [Fact]
    public async Task ABankHasNoReturnOnCapitalNorDebtAndSaysWhy()
    {
        var report = await Read(Company("ITUB4"), "ITUB4");
        Assert.Equal(10, report.Incomes.Count);
        // The provider gives total assets over total liabilities as the current ratio of a bank.
        Assert.True(report.Ratios is { RoePct: 21.93, NetMarginPct: 11.84, RoicPct: null, NetDebtToEbitda: null, CurrentLiquidity: null, EbitdaMarginPct: null });
        Assert.All(["roicPct", "netDebtToEbitda", "currentLiquidity", "ebitdaMarginPct"], key => Assert.Equal("financial_institution", report.Reasons![key]));
        Assert.All(report.Balances, b => Assert.True(b is { GrossDebtBn: null, NetDebtBn: null, EquityBn: > 0, CashAndEquivalentsBn: > 0 }));
        Assert.All(report.Incomes, i => Assert.True(i is { EbitBn: null, EbitdaBn: null, RevenueBn: > 0 }));
    }

    [Fact]
    public async Task AnInsurerIsKnownByItsSector()
    {
        await List(Listed("TEST3", "stock", "Financeiro"));
        var report = await Read(Synthetic([Year(2025, 5e9)]), "TEST3");
        Assert.Equal(("financial_institution", "financial_institution", "missing_input"),
            (report.Reasons!["roicPct"], report.Reasons["netDebtToEbitda"], report.Reasons["currentLiquidity"]));
        Assert.Equal("Empresa Teste", report.CompanyName);
    }

    [Fact]
    public async Task WhatTheSourceLeavesOutIsNullAndZeroStaysZero()
    {
        var report = await Read(Synthetic([Year(2025, null, 0)]), "TEST3");
        Assert.True(report.Incomes[0] is { RevenueBn: null, NetIncomeBn: 0, NetMarginPct: null, EpsBrl: null });
        // Half of a sum is not the sum.
        Assert.True(report.Balances[0] is { CashAndEquivalentsBn: null, GrossDebtBn: null, NetDebtBn: null, EquityBn: 4 });
        Assert.True(report.CashFlows[0] is { OperatingCfBn: 0, InvestingCfBn: -1, FinancingCfBn: null, FreeCashFlowBn: null });
        Assert.Equal((10, (double?)null, "missing_input"), (report.Ratios.RoePct, report.Ratios.RoicPct, report.Reasons!["roicPct"]));
    }

    [Theory]
    [InlineData(5, 0, 2e9, "six_consecutive_years_required")]
    [InlineData(7, 2022, 2e9, "six_consecutive_years_required")]
    [InlineData(6, 0, -1d, "non_positive_series")]
    [InlineData(6, 0, null, "missing_input")]
    [InlineData(6, 0, 2e9, null)]
    public async Task GrowthNeedsSixPositiveYearsInARow(int count, int missing, double? middle, string? reason)
    {
        var report = await Read(Synthetic(Enumerable.Range(0, count).Select(i => 2025 - i).Where(y => y != missing)
            .Select(y => Year(y, y == 2023 ? middle : 2e9))), "TEST3");
        Assert.Equal(reason is null ? 0 : (double?)null, report.Ratios.CagrRevenue5yPct);
        Assert.Equal(reason, report.Reasons!.GetValueOrDefault("cagrRevenue5yPct"));
    }

    [Theory]
    [InlineData("fii")]
    [InlineData("etf")]
    [InlineData("fi-infra")]
    [InlineData("warrant")]
    public async Task AClassWithoutStatementsIsNotAsked(string subType)
    {
        await List(Listed("TEST11", subType));
        var net = Company("PETR4");
        Assert.Equal(ReadingReasons.NotApplicable, (await Instance(net).ReadAsync("TEST11", StatementPeriod.Annual, default)).Reason);
        Assert.Empty(net.Asked);
    }

    [Fact]
    public async Task AUnitIsReadAndACodeNobodyClassifiedIsNotGuessed()
    {
        var net = Synthetic([Year(2025, 5e9)]);
        // Without the list of tickers a code with 11 may be a fund as well as a unit.
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance(net).ReadAsync("TEST11", StatementPeriod.Annual, default)).Reason);
        Assert.Empty(net.Asked);
        await List(Listed("TEST11", "unit"));
        Assert.Single((await Read(net, "TEST11")).Incomes);
    }

    [Fact]
    public async Task ABdrHasRatiosButNoAmountOfUnknownCurrency()
    {
        await List(Listed("TEST34", "bdr"));
        var report = await Read(Synthetic(Enumerable.Range(2020, 6).Select(y => Year(y, 2e9))), "TEST34");
        Assert.Equal((10, 0), (report.Ratios.RoePct, report.Ratios.CagrRevenue5yPct));
        Assert.All(report.Incomes, i => Assert.True(i is { RevenueBn: null, NetIncomeBn: null, EbitBn: null, EpsBrl: null, NetMarginPct: 50 }));
        Assert.True(report.Balances[0] is { TotalAssetsBn: null, EquityBn: null });
        Assert.True(report.CashFlows[0] is { OperatingCfBn: null, InvestingCfBn: null });
        Assert.Equal("currency_unverified", report.Reasons!["amounts"]);
    }

    [Fact]
    public async Task TheSecondReadOfTheDayAsksNobodyEvenInAnotherInstance()
    {
        var net = Company("PETR4");
        var reader = Instance(net);
        var first = await reader.ReadAsync("PETR4", StatementPeriod.Annual, default);
        var again = await reader.ReadAsync("PETR4", StatementPeriod.Annual, default);
        var other = await Read(net, "PETR4");
        Assert.Equal(4, net.Asked.Length);
        Assert.Equal((first.Value!.FetchedAt, first.Value.FetchedAt), (again.Value!.FetchedAt, other.FetchedAt));
        Assert.Equal(JsonSerializer.Serialize(first.Value), JsonSerializer.Serialize(other));
        Assert.NotNull(await _repo.GetSharedListAsync("financials-PETR4-annual", default));
        Assert.Null(await _repo.GetSharedListAsync("financials-PETR4-quarterly", default));
    }

    [Fact]
    public async Task TwoReadersAtOnceAskOnce()
    {
        var net = Company("PETR4");
        var reader = Instance(net);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => reader.ReadAsync("PETR4", StatementPeriod.Annual, default)));
        Assert.Equal(4, net.Asked.Length);
    }

    private async Task<string> Stored(int days)
    {
        await Read(Company("PETR4"), "PETR4");
        var kept = (await _repo.GetSharedListAsync("financials-PETR4-annual", default))!;
        await _repo.SaveSharedListAsync("financials-PETR4-annual", kept with { CollectedAt = DateTimeOffset.UtcNow.AddDays(-days) }, default);
        return JsonSerializer.Deserialize<JsonElement>(kept.Parts[0])[0].GetProperty("FetchedAt").GetString()!;
    }

    [Fact]
    public async Task WithLittleOfTheMonthLeftTheStoredOneIsServedWithItsDate()
    {
        var at = await Stored(days: 8);
        var net = new Net { Remaining = 49_999 };
        var reader = Instance(net);
        // Another reading tells the process what is left of the month.
        await reader.ReadAsync("VALE3", StatementPeriod.Annual, default);
        var asked = net.Asked.Length;
        var kept = await reader.ReadAsync("PETR4", StatementPeriod.Annual, default);
        Assert.Equal(asked, net.Asked.Length);
        Assert.Equal((10, at), (kept.Value!.Incomes.Count, kept.Value.FetchedAt));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("income-statement")]
    [InlineData("financial-data")]
    public async Task AFailureKeepsTheStoredOneAndIsNotRepeatedAtOnce(string? refused)
    {
        var at = await Stored(days: 8);
        var net = Company("PETR4");
        net.Refused = refused;
        net.Down = refused is null;
        var reader = Instance(net);
        Assert.Equal(at, (await reader.ReadAsync("PETR4", StatementPeriod.Annual, default)).Value!.FetchedAt);
        var asked = net.Asked.Length;
        await reader.ReadAsync("PETR4", StatementPeriod.Annual, default);
        Assert.Equal(asked, net.Asked.Length);
    }

    [Fact]
    public async Task AfterAWeekTheStatementsAreAskedAgain()
    {
        var at = await Stored(days: 8);
        Assert.NotEqual(at, (await Read(Company("PETR4"), "PETR4")).FetchedAt);
    }

    [Fact]
    public async Task HalfAnAnswerIsNeitherShownNorStored()
    {
        var net = Company("PETR4");
        net.Refused = "cash-flow";
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance(net).ReadAsync("PETR4", StatementPeriod.Annual, default)).Reason);
        Assert.Null(await _repo.GetSharedListAsync("financials-PETR4-annual", default));
    }

    [Fact]
    public async Task ACompanyTheSourceDoesNotKnowIsNotAnEmptyReport() =>
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance(new Net()).ReadAsync("TEST3", StatementPeriod.Annual, default)).Reason);

    [Fact]
    public async Task ARestrictedIndicatorIsHiddenHereToo()
    {
        await List(Listed("KLBN11", "unit"), Listed("BBAS3", "stock"));
        var unit = await Read(Synthetic([new { type = "yearly", endDate = "2025-12-31", basicEarningsPerCommonShare = 1 }]), "KLBN11");
        Assert.Equal((null, "restricted"), (unit.Ratios.RoePct, unit.Reasons!["roePct"]));
        Assert.Equal((null, "restricted"), (unit.Incomes[0].EpsBrl, unit.Reasons["epsBrl"]));
        Assert.Equal("restricted", (await Read(Company("PETR4"), "BBAS3")).Reasons!["roicPct"]);
    }

    [Fact]
    public async Task TheThreeRoutesServeTheReaderOnlyToWhoSignedIn()
    {
        var net = Company("PETR4");
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => "test-key"));
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => net));
            });
        });
        using var anonymous = host.CreateClient();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        foreach (var prefix in new[] { "/api/v1/market", "/api/market", "/api/v1/intelligence" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(prefix + "/financials/PETR4")).StatusCode);
            var body = JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync(prefix + "/financials/PETR4"));
            Assert.Equal(("brapi", 10), (body.GetProperty("source").GetString(), body.GetProperty("incomes").GetArrayLength()));
        }
        Assert.Equal(4, net.Asked.Length);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/market/financials/TEST11")).StatusCode);
    }

    private sealed class Statements(SourceReading<CvmFinancialsPayload> answer) : IFinancialStatementsReader
    {
        public List<(string, StatementPeriod)> Asked { get; } = [];
        public Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct)
        {
            Asked.Add((ticker, period));
            return Task.FromResult(answer);
        }
    }

    private sealed class Analysis : IInvestorAnalysis
    {
        public AnalyzeAssetRequest? Received { get; private set; }
        public object GetStatus() => new { };
        public Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct)
        {
            Received = body;
            return Task.FromResult<object>(new { });
        }
        public Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct) => throw new NotSupportedException();
        public Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct) => throw new NotSupportedException();
    }

    private static AnalyzeAssetRequest Request(string? ticker, string assetClass = "Ações BR") =>
        new(ticker, "nome", assetClass, null, 22, "BRL", null, null, 98, null, false);

    [Fact]
    public async Task TheAnalysisReceivesTheStatementsOfTheSource()
    {
        var statements = new Statements(await Read(Company("PETR4"), "PETR4"));
        var analysis = new Analysis();
        await new AnalyzeAsset(statements, analysis).ExecuteAsync(Request(" petr4.sa "), default);
        Assert.Equal(("PETR4", StatementPeriod.Annual), Assert.Single(statements.Asked));
        var dre = analysis.Received!.DreSummary!.Value;
        Assert.Equal((6, 2020, 2025), (dre.GetArrayLength(), dre[0].GetProperty("year").GetInt32(), dre[5].GetProperty("year").GetInt32()));
        Assert.Equal("brapi", analysis.Received.Fundamentals!.Value.GetProperty("source").GetString());
        Assert.Null(analysis.Received.Score);
    }

    [Fact]
    public async Task TheAnalysisGoesOnWithoutStatements()
    {
        var statements = new Statements(new(ReadingReasons.NotAvailable));
        var analysis = new Analysis();
        await new AnalyzeAsset(statements, analysis).ExecuteAsync(Request("PETR4"), default);
        Assert.Null(analysis.Received!.DreSummary);
        await new AnalyzeAsset(statements, analysis).ExecuteAsync(Request("TEST11", "FIIs"), default);
        await new AnalyzeAsset(statements, analysis).ExecuteAsync(Request("../x"), default);
        await new AnalyzeAsset(statements, analysis).ExecuteAsync(Request(null), default);
        Assert.Single(statements.Asked);
    }

    [Theory]
    [InlineData("reference", "annual.v1", "annual")]
    [InlineData("brapi", "quarterly.v1", "quarterly")]
    public async Task TheAnalysisTrustsOnlyTheYearsOfAKnownSource(string source, string method, string period)
    {
        var report = await Read(Company("PETR4"), "PETR4") with { Source = source, Method = method, Period = period };
        Assert.Null(AnalyzeAsset.AnalysisContext(Request("PETR4"), report).DreSummary);
    }
}
