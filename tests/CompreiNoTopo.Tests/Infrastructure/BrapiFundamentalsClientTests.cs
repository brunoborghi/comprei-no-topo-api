using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Statements, real estate funds, screener and composition. The answers are the recorded ones, but for the screener
// and the composition: these ask for a key, and their answers here follow the schema the provider publishes.
public sealed class BrapiFundamentalsClientTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly List<string> _asked = [];

    public void Dispose() => _cache.Dispose();

    private sealed class Provider(List<string> asked, string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            asked.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private BrapiClient Answering(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new StubHttpClientFactory(new Provider(_asked, body, status)), new(_cache, _repo), () => "test-key");

    private static T Only<T>(BrapiBatch<BrapiRow<T>> batch)
    {
        Assert.Empty(batch.Failed);
        return Assert.Single(batch.Rows).Data!;
    }

    [Fact]
    public async Task TheYearsComeWithTheDayEachWasFiled()
    {
        var income = Only(await Answering(Recorded("stocks-income-statement.PETR4")).IncomeStatementsAsync(["PETR4"], StatementPeriod.Annual, null, default));
        Assert.Equal(16, income.Count);
        Assert.True(income[0] is
        {
            Type: "yearly", EndDate: "2025-12-31", FilingDate: "2026-03-05", ConsolidationType: "consolidated", TotalRevenue: 497549000000,
            GrossProfit: 236998000000, Ebit: 145628000000, CleanEbitda: 230016000000, NetIncome: 110605000000, BasicEarningsPerCommonShare: 8.54
        });
        Assert.Null(income[^1].FilingDate); // 2010

        var balance = Only(await Answering(Recorded("stocks-balance-sheet.PETR4")).BalanceSheetsAsync(["PETR4"], StatementPeriod.Annual, null, default));
        // The equity is in one field and not in the other.
        Assert.All(balance, b => Assert.True(b is { TotalAssets: > 0, Cash: > 0, LongTermLoansAndFinancing: > 0, ShareholdersEquity: > 0, TotalStockholderEquity: null }));

        var cash = Only(await Answering(Recorded("stocks-cash-flow.PETR4")).CashFlowsAsync(["PETR4"], StatementPeriod.Annual, null, default));
        Assert.True(cash[0] is { OperatingCashFlow: 200333000000, InvestmentCashFlow: -86114000000, FinancingCashFlow: -97122000000, FreeCashFlow: 114219000000 });

        Assert.Equal(["/api/v2/stocks/income-statement?symbols=PETR4&period=annual", "/api/v2/stocks/balance-sheet?symbols=PETR4&period=annual",
            "/api/v2/stocks/cash-flow?symbols=PETR4&period=annual"], _asked);
    }

    [Fact]
    public async Task TheQuartersAreIsolatedAndAddUpToTheYear()
    {
        var from = new DateOnly(2024, 1, 1);
        var quarters = Only(await Answering(Recorded("stocks-income-statement.PETR4.quarterly")).IncomeStatementsAsync(["PETR4"], StatementPeriod.Quarterly, from, default));
        Assert.Equal("/api/v2/stocks/income-statement?symbols=PETR4&period=quarterly&startDate=2024-01-01", Assert.Single(_asked));
        var year = quarters.Where(q => q.EndDate!.StartsWith("2025-", StringComparison.Ordinal)).ToArray();
        Assert.Equal((4, 497549000000d), (year.Length, year.Sum(q => q.TotalRevenue!.Value)));
        // The company does not file the earnings per share of the last quarter alone.
        Assert.Null(year.Single(q => q.EndDate == "2025-12-31").BasicEarningsPerCommonShare);
        var cash = Only(await Answering(Recorded("stocks-cash-flow.PETR4.quarterly")).CashFlowsAsync(["PETR4"], StatementPeriod.Quarterly, from, default));
        Assert.Equal(200333000000d, cash.Where(q => q.EndDate!.StartsWith("2025-", StringComparison.Ordinal)).Sum(q => q.OperatingCashFlow!.Value));
        Assert.All(Only(await Answering(Recorded("stocks-balance-sheet.PETR4.quarterly")).BalanceSheetsAsync(["PETR4"], StatementPeriod.Quarterly, from, default)),
            b => Assert.True(b is { Type: "quarterly", ShareholdersEquity: > 0 }));
    }

    [Fact]
    public async Task WhatABankDoesNotReportStaysAbsent()
    {
        var income = Only(await Answering(Recorded("stocks-income-statement.ITUB4")).IncomeStatementsAsync(["ITUB4"], StatementPeriod.Annual, null, default));
        Assert.All(income, i => Assert.True(i is { TotalRevenue: > 0, Ebit: null, CleanEbitda: null }));
        var balance = Only(await Answering(Recorded("stocks-balance-sheet.ITUB4")).BalanceSheetsAsync(["ITUB4"], StatementPeriod.Annual, null, default));
        Assert.All(balance, b => Assert.True(b is { ShareholdersEquity: > 0, LoansAndFinancing: null, LongTermLoansAndFinancing: null }));
    }

    [Fact]
    public async Task TheRatiosAreReadNowAndByPeriod()
    {
        var now = Only(await Answering(Recorded("stocks-financial-data.PETR4")).FinancialDataAsync(["PETR4"], default));
        Assert.True(now is { EndDate: "2026-09-30", ReturnOnInvestedCapital: > 0 and < 1, NetDebtToEbitda: > 0, CurrentRatio: > 0, EbitdaMargins: < 1, ProfitMargins: < 1 });
        var years = Only(await Answering(Recorded("stocks-financial-data.PETR4.history")).FinancialHistoryAsync(["PETR4"], StatementPeriod.Annual, null, default));
        Assert.Equal((16, "2025-12-31"), (years.Count, years[0].EndDate));
        Assert.Equal("/api/v2/stocks/financial-data?symbols=PETR4&mode=history&period=annual", _asked[^1]);
        Assert.True(Only(await Answering(Recorded("stocks-statistics.PETR4")).StatisticsAsync(["PETR4"], default)) is { EnterpriseToEbitda: > 0 });
    }

    [Fact]
    public async Task TheFundIsReadInItsFiveRoutes()
    {
        var fund = Assert.Single((await Answering(Recorded("fii-indicators.MXRF11")).FiiIndicatorsAsync(["MXRF11"], default)).Rows);
        Assert.True(fund is { Symbol: "MXRF11", SegmentType: "papel", TipoGestao: "Ativa", PriceToNav: > 0, DividendYield12m: > 0 and < 1, Equity: > 0, TotalInvestors: > 0 });
        Assert.Equal(new DateOnly(2026, 11, 1), BrapiDay.Of(fund.AsOfDate));

        var months = (await Answering(Recorded("fii-indicators-history.MXRF11")).FiiIndicatorsHistoryAsync(["MXRF11"], new(2026, 1, 1), default)).Rows;
        Assert.Equal((11, new DateOnly(2026, 11, 1)), (months.Count, BrapiDay.Of(months[0].ReferenceDate))); // newest first

        var buildings = Assert.Single((await Answering(Recorded("fii-properties.HGLG11")).FiiPropertiesAsync(["HGLG11"], default)).Rows);
        Assert.True(buildings is { ReferenceDate: "2026-09-30", Summary: { Count: 36, VacancyRate: > 0 and < 1, TotalArea: > 0 }, Properties.Count: 36 });
        Assert.True(buildings.Properties![0] is { Name: not null, PropertyClass: not null, Area: > 0, RevenueShare: > 0 and < 1 });

        // A fund of paper may own buildings, without a rate of vacancy.
        var paper = Assert.Single((await Answering(Recorded("fii-properties.MXRF11")).FiiPropertiesAsync(["MXRF11"], default)).Rows);
        Assert.True(paper.Summary is { Count: 18, VacancyRate: null });

        var quarters = (await Answering(Recorded("fii-properties-history.HGLG11")).FiiPropertiesHistoryAsync(["HGLG11"], new(2024, 1, 1), default)).Rows;
        Assert.All(quarters, q => Assert.True(q is { ReferenceDate: not null, Summary.VacancyRate: > 0 and < 1 }));

        var portfolio = Assert.Single((await Answering(Recorded("fii-portfolio.HGLG11")).FiiPortfolioAsync(["HGLG11"], default)).Rows);
        Assert.Contains(portfolio.Allocations!, a => a is { AssetClass: "real_estate", Value: null });
        Assert.Contains(portfolio.Allocations!, a => a is { AssetClass: "cri", Value: > 0 });

        Assert.Equal(["/api/v2/fii/indicators?symbols=MXRF11", "/api/v2/fii/indicators/history?symbols=MXRF11&startDate=2026-01-01",
            "/api/v2/fii/properties?symbols=HGLG11", "/api/v2/fii/properties?symbols=MXRF11", "/api/v2/fii/properties/history?symbols=HGLG11&startDate=2024-01-01",
            "/api/v2/fii/portfolio?symbols=HGLG11&include=allocations"], _asked);
    }

    private const string Listed = """
        {"symbol":"TEST3","name":"Synthetic","assetType":"stock","subType":"stock","sector":"Energy","b3Classification":{"sector":"Energia","subsector":"A","segment":"B"},
        "isActive":true,"logoUrl":null,"quote":{"lastPrice":10,"changePercent":2.81,"volume":1,"marketCap":5000000000}
        """;
    private const string Pages = "\"pagination\":{\"page\":2,\"limit\":60,\"totalItems\":130,\"totalPages\":3,\"hasNextPage\":true}";

    [Fact]
    public async Task TheScreenersSendTheLimitsAsGivenAndReadThePage()
    {
        var stocks = await Answering($$$"""{"results":[{{{Listed}}},"metrics":{"trailingPE":null,"returnOnEquity":0.18},"fundamentalsUpdatedAt":null}],{{{Pages}}}}""")
            .ScreenStocksAsync(new("óleo & gás", "Energia", "returnOnEquity", false, 2, 60, new Dictionary<string, double> { ["returnOnEquityMin"] = 0.15 }), default);
        Assert.Equal("/api/v2/stocks/screener?search=%C3%B3leo%20%26%20g%C3%A1s&sector=Energia&sortBy=returnOnEquity&sortOrder=asc&page=2&limit=60&returnOnEquityMin=0.15", _asked[^1]);
        Assert.True(stocks is { Answered: true, Value.Pagination: { TotalItems: 130, HasNextPage: true } });
        var stock = Assert.Single(stocks.Value!.Results);
        Assert.True(stock is { Symbol: "TEST3", Quote.ChangePercent: 2.81, B3Classification.Sector: "Energia", Metrics: { TrailingPE: null, ReturnOnEquity: 0.18 } });

        var funds = await Answering($$$"""{"results":[{{{Listed}}},"fund":{"cnpj":"1","type":"fii","segment":"Logística"},"metrics":{"priceToNav":0.9,"averageDailyTradedValue":1000000}}],{{{Pages}}}}""")
            .ScreenFundsAsync(new(null, "Logística", "averageDailyTradedValue", true, 1, 20, new Dictionary<string, double>()), default);
        Assert.Equal("/api/v2/funds/screener?assetType=fii&segment=Log%C3%ADstica&sortBy=averageDailyTradedValue&sortOrder=desc&page=1&limit=20", _asked[^1]);
        Assert.True(Assert.Single(funds.Value!.Results) is { Fund.Segment: "Logística", Metrics: { PriceToNav: 0.9, AverageDailyTradedValue: 1000000, DividendYield: null } });
    }

    [Fact]
    public async Task TheCompositionIsAskedByTheCodeOfOneFundAndNothingElse()
    {
        const string body = """
            {"funds":[{"symbol":"TEST11","cnpj":"1","name":"Synthetic","assetType":"etf","referenceDate":"2026-09-30","netAssets":1,"view":"lookthrough",
            "summary":{"holdingsCount":1,"resolvedPercent":98.5},"holdings":[{"rank":1,"symbol":null,"name":"Company","assetClass":"foreign","country":"US",
            "sector":"Technology","weightPercent":5.5}],"pagination":{"page":1,"limit":500,"totalItems":1,"totalPages":1,"hasNextPage":false}}]}
            """;
        var fund = Assert.Single((await Answering(body).FundHoldingsAsync("TEST11.SA", 1, default)).Value!);
        Assert.Equal("/api/v2/funds/holdings?symbols=TEST11&view=lookthrough&limit=500&page=1", Assert.Single(_asked));
        Assert.True(fund is { Symbol: "TEST11", ReferenceDate: "2026-09-30", Summary.ResolvedPercent: 98.5, Pagination.HasNextPage: false });
        Assert.True(Assert.Single(fund.Holdings!) is { Symbol: null, Name: "Company", Country: "US", WeightPercent: 5.5 });
        // Unknown to the provider is an answer. A refusal is not.
        Assert.True(await Answering("{}", HttpStatusCode.NotFound).FundHoldingsAsync("TEST12", 1, default) is { Answered: true, Value.Count: 0 });
        Assert.False((await Answering("{}", HttpStatusCode.BadRequest).FundHoldingsAsync("TEST12", 1, default)).Answered);
    }

    [Fact]
    public async Task TheDetailStopsBeforeTheScreenerWhenTheMonthIsNearItsEnd()
    {
        _repo.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(45_000, 500_000, DateTimeOffset.UtcNow) };
        var client = Answering("{\"results\":[],\"fiis\":[]," + Pages + "}");
        Assert.Equal(["TEST3"], (await client.IncomeStatementsAsync(["TEST3"], StatementPeriod.Annual, null, default)).Failed);
        Assert.Equal(["TEST11"], (await client.FiiPropertiesAsync(["TEST11"], default)).Failed);
        Assert.Empty(_asked);
        Assert.True((await client.ScreenStocksAsync(new(null, null, "marketCap", true, 1, 20, new Dictionary<string, double>()), default)).Answered);
    }
}
