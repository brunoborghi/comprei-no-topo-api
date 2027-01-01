using System.Net;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MarketReading = CompreiNoTopo.Application.UseCases.Market.MarketReading;

namespace CompreiNoTopo.Tests.Infrastructure;

// The indicators of brapi: their units, their place before the own calculation, and the difference to the scraped ones.
public sealed class BrapiIndicatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 12, 30);
    private static readonly FundamentusRow None = new(null, null, null, null, null, null, null, null);

    private static MarketReading Brapi(FundamentusRow values, DateTimeOffset? at = null, string? cnpj = null) => new("brapi", at ?? Now, values, "Synthetic", cnpj);

    private static OfficialIndicators Own(string ticker, params (string Key, double Value)[] metrics)
    {
        var report = new OfficialIndicators(ticker, "Ações BR", "CVM+B3", Now) { IssuerId = "issuer" };
        foreach (var (key, value) in metrics) report.Add(key, value, "x", "own");
        return report;
    }

    private static ConsolidatedMarket Read(string ticker, FundamentusRow values, OfficialIndicators? own, DateTimeOffset? at = null) =>
        ConsolidatedMarket.Merge("Ações BR", [Brapi(values, at)], [], Now, null).Prefer(ticker, own, Now);

    [Fact]
    public void FractionsBecomePercentagePointsAndWhatIsAbsentStaysAbsent()
    {
        var (ticker, stock) = BrapiIndicators.Row(new BrapiScreenedStock("TEST3", "Synthetic", "stock", null, null, null,
            new(10.5, 1.2, 4.58, 10.35, 37.32, 0.2, 0.0712, 0.2773, 0.4, 2, 0.1)))!.Value;
        Assert.Equal("TEST3", ticker);
        Assert.Equal(new(10.5, 1.2, 27.73, 7.12, 4.58, null, null, null, 10.35, 37.32), stock.Values);

        var (_, fund) = BrapiIndicators.Row(new BrapiScreenedFund("TEST11", "Synthetic", "fii", null, new("97521225000125", "fii", "papel", null),
            new(1e6, 0.13284753, 0.1, 9.29, 0.96, 5e9, 1000, -0.1)))!.Value;
        Assert.Equal(new(null, 0.96, null, 13.2848, null, null, null, null, null, 9.29), fund.Values);
        // As the own calculation and the pages write it, or no fund would ever be the same one.
        Assert.Equal("97.521.225/0001-25", fund.Cnpj);

        // Zero is a value of the source. Null is not zero.
        var (_, some) = BrapiIndicators.Row(new BrapiScreenedStock("TEST4", null, "unit", null, null, null,
            new(null, null, null, null, null, null, 0, null, null, null, null)))!.Value;
        Assert.Equal(None with { DividendYieldPct = 0 }, some.Values);
    }

    [Theory]
    [InlineData("TEST34", "bdr")]
    [InlineData("TEST3F", "stock")]
    [InlineData("TEST3", "stock")] // nothing to tell
    public void OnlyWhatTheRouteServesIsKept(string ticker, string kind) =>
        Assert.Null(BrapiIndicators.Row(new BrapiScreenedStock(ticker, null, kind, null, null, null,
            ticker == "TEST3" ? null : new(1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1))));

    [Fact]
    public void TheProviderComesFirstAndTheOwnCalculationOnlyChecks()
    {
        var item = Read("TEST3", None with { Pl = 10, Pvp = 2, RoePct = 20 }, Own("TEST3", ("pl", 12), ("pvp", 2.05), ("lpa", 3), ("roePct", 20.4)));
        Assert.Equal((10, 2, 20), (item.Data.Pl, item.Data.Pvp, item.Data.RoePct));
        Assert.Equal(("brapi", "divergent"), (item.Checks["pl"].Selected, item.Checks["pl"].Status));
        Assert.Equal(new Dictionary<string, double> { ["brapi"] = 10, ["CVM+B3"] = 12 }, item.Checks["pl"].Values);
        Assert.Equal(("brapi", "consistent"), (item.Checks["pvp"].Selected, item.Checks["pvp"].Status));
        Assert.Equal("consistent", item.Checks["roePct"].Status);
        // What the provider does not have comes from the own calculation, and says so.
        Assert.Equal((3, "CVM+B3"), (item.Data.Lpa, item.Checks["lpa"].Selected));
        Assert.Equal("brapi+CVM+B3", item.Origin);
        Assert.Null(item.Data.FfoYieldPct);
    }

    [Fact]
    public void APercentageIsCheckedByTheSameRelativeFivePercent()
    {
        // Less than half a point apart, and yet 20%.
        var item = Read("TEST3", None with { DividendYieldPct = 2 }, Own("TEST3", ("dividendYieldPct", 2.4)));
        Assert.Equal((2, "divergent"), (item.Data.DividendYieldPct, item.Checks["dividendYieldPct"].Status));
        Assert.Equal("brapi", item.Origin);
    }

    [Fact]
    public void AnOldCollectionGivesWayToTheOwnCalculation()
    {
        var old = Now.AddDays(-2);
        var item = Read("TEST3", None with { Pl = 10, Pvp = 2 }, Own("TEST3", ("pl", 12)), old);
        Assert.Equal((12, "CVM+B3"), (item.Data.Pl, item.Checks["pl"].Selected));
        Assert.Null(item.Data.Pvp);
        Assert.Equal("CVM+B3", item.Origin);
        // With nothing else it is still told, with its own date.
        var alone = Read("TEST3", None with { Pl = 10 }, null, old);
        Assert.Equal((10, old, "brapi"), (alone.Data.Pl, alone.CollectedAt, alone.Origin));
    }

    [Fact]
    public void ARestrictedIndicatorIsNotUnlockedByTheNewSource()
    {
        var reading = Brapi((None with { Pl = 10, Pvp = 2, RoePct = 5 }).Withhold("KLBN11"));
        var item = ConsolidatedMarket.Merge("Ações BR", [reading], [], Now, null).Prefer("KLBN11", Own("KLBN11", ("pl", 9)), Now);
        Assert.Null(item.Data.Pl);
        Assert.Null(item.Data.RoePct);
        Assert.Equal(2, item.Data.Pvp);
        Assert.Null(Assert.Single(item.Sources).Values.Pl);
        Assert.False(item.Checks.TryGetValue("pl", out var check) && check.Values.ContainsKey("brapi"));
        // The exception was verified for the own number, so that is the one that goes out.
        var verified = Own("KLBN11", ("pl", 9));
        verified.Add("netIncome", 1, "BRL", "own", "cross_checked");
        Assert.Equal(9, ConsolidatedMarket.Merge("Ações BR", [reading], [], Now, null).Prefer("KLBN11", verified, Now).Data.Pl);
    }

    [Fact]
    public void WhatTheOwnReportTookFromAPageDoesNotLeave()
    {
        var report = Own("TEST3", ("pl", 12)) with { Source = "CVM+B3+Investidor10" };
        report.Add("dividendYieldPct", 7, "%", "Investidor10 by record date / B3 close, 12m", "provisional");
        report.Add("evEbitda", 5, "x", "Investidor10 firm value / CVM TTM EBITDA", "provisional");
        report.Issues.AddRange(["provisional_cash_history", "external_firm_value", "missing_close"]);
        var clean = MarketEnrichment.WithoutPages(report);
        Assert.Equal("pl", Assert.Single(clean.Metrics).Key);
        Assert.Equal("CVM+B3", clean.Source);
        Assert.Equal(["missing_close"], clean.Issues);
        Assert.Equal(3, report.Metrics.Count);
    }

    [Theory]
    [InlineData(10, 12, 16.67)]
    [InlineData(12, 10, 16.67)]
    [InlineData(-5, 5, 200)]
    [InlineData(0, 0, 0)]
    [InlineData(0, 3, 100)]
    [InlineData(0.05, 0.06, 0)] // the rounding of a page
    public void TheDifferenceIsRelativeToTheLargerAndIgnoresTheRounding(double a, double b, double expected) =>
        Assert.Equal(expected, IndicatorDifference.Percent(a, b), 2);

    [Fact]
    public void OnlyTheSameIndicatorOfTheSameCollectionIsCompared()
    {
        var brapi = Brapi(None with { Pl = 10, Pvp = 1, DividendYieldPct = 5, EvEbitda = 4, RoicPct = 9 });
        MarketReading Page(FundamentusRow values, DateTimeOffset at) => new("fundamentus", at, values);
        var pairs = ComparisonDays.Pairs("TEST3", brapi, Page(None with { Pl = 12, Pvp = 1, RoePct = 3, DividendYieldPct = 0, EvEbitda = 0 }, Now.AddMinutes(-20))).ToArray();
        // The page writes a multiple it does not have as zero. A yield of zero is a statement.
        Assert.Equal([("pl", 16.67), ("pvp", 0), ("dividendYieldPct", 100)], pairs.Select(p => (p.Indicator, p.DiffPct)));
        Assert.All(pairs, p => Assert.Equal(("fundamentus", "TEST3", Day), (p.Source, p.Ticker, p.Day)));
        // Another price, another ratio: hours apart it would measure the market and not the sources.
        Assert.Empty(ComparisonDays.Pairs("TEST3", brapi, Page(None with { Pl = 12 }, Now.AddHours(-6))));
        // Restricted: it leaves by no source, so there is nothing to decide about it.
        Assert.Equal(["pvp"], ComparisonDays.Pairs("KLBN11", brapi, Page(None with { Pl = 12, Pvp = 1 }, Now)).Select(p => p.Indicator));
    }

    [Fact]
    public void TheReportHasTheMedianOfThePairsAndTheTickersAboveFivePercent()
    {
        static ComparedPair Pair(string indicator, string ticker, int day, double diff, string source = "fundamentus") =>
            new(indicator, source, ticker, new(2026, 12, day), diff);
        var report = ComparisonDays.Report([Pair("pl", "TEST3", 1, 1), Pair("pl", "TEST3", 2, 3), Pair("pl", "TEST4", 2, 40), Pair("pl", "TEST5", 3, 9),
            Pair("pl", "TEST3", 2, 30, "investidor10"), Pair("pvp", "TEST3", 5, 0)])!;
        Assert.Equal(["pl", "pvp"], report.Indicators.Select(i => i.Indicator));
        var pl = report.Indicators[0];
        Assert.Equal((5, 9, "2026-12-01", "2026-12-03"), (pl.Compared, pl.MedianDiffPct, pl.Since, pl.Until));
        // By the median of each ticker, the largest first: one odd day does not put TEST3 there.
        Assert.Equal(["TEST4", "TEST5"], pl.Above5Pct);
        Assert.Equal((1, 0), (report.Indicators[1].Compared, report.Indicators[1].MedianDiffPct));
        Assert.Empty(report.Indicators[1].Above5Pct);
        Assert.Null(ComparisonDays.Report([]));
    }
}

public sealed class FundamentalsComparisonHttpTests
{
    private sealed class Empty : IFundamentalsComparisonReader
    {
        public Task<SourceReading<FundamentalsComparison>> ReadAsync(CancellationToken ct) =>
            Task.FromResult(new SourceReading<FundamentalsComparison>(ReadingReasons.NotAvailable));
    }

    [Fact]
    public async Task OnlyTheAdministratorReadsTheReportAndBeforeTheFirstCollectionThereIsNone()
    {
        const string route = "/api/v1/admin/market/fundamentals/compare";
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.UseSetting("Security:AdminEmails", "admin@test.com");
            builder.ConfigureTestServices(services => services.AddSingleton<IAccountStatus, ActiveAccount>()
                .AddSingleton<IFundamentalsComparisonReader, Empty>());
        });
        async Task<(HttpStatusCode, string)> Get(string? email)
        {
            using var client = host.CreateClient();
            if (email != null) client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, email == "admin@test.com"));
            using var response = await client.GetAsync(route);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(null)).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("user@test.com")).Item1);
        var (status, body) = await Get("admin@test.com");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("\"not_available\"", body);
    }
}
