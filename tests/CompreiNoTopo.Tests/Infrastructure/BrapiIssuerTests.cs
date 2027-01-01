using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Xunit;
using MarketReading = CompreiNoTopo.Application.UseCases.Market.MarketReading;

namespace CompreiNoTopo.Tests.Infrastructure;

// Whose company a share is, without the scraped page, and what the two routes of the app answer without it.
public sealed class BrapiIssuerTests
{
    private const string A = "11.222.333/0001-81", B = "33.000.167/0001-01", C = "11.728.688/0001-47", D = "00.000.000/0001-91";
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly FundamentusRow None = new(null, null, null, null, null, null, null, null);

    [Theory]
    [InlineData(A, B, C, D, A, "pinned")]
    [InlineData(null, B, C, D, B, "official")]
    [InlineData(null, null, C, D, C, "brapi")]
    [InlineData(null, null, null, D, D, "page")]
    [InlineData(null, null, null, null, null, "missing")]
    public void TheIssuerComesFromTheFirstSourceThatHasIt(string? pinned, string? official, string? brapi, string? page, string? cnpj, string origin) =>
        Assert.Equal(new(cnpj, origin), IssuerIdentity.Of(pinned, official, brapi, page));

    [Theory]
    [InlineData("33000167000101", B)]
    [InlineData(B, B)]
    [InlineData("00000000000191", D)]
    [InlineData("33000167000102", null)] // the last digit
    [InlineData("33000167000111", null)] // the first of the two
    [InlineData("00000000000000", null)]
    [InlineData("3300016700010", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ANumberThatDoesNotCloseIsAbsent(string? raw, string? expected) => Assert.Equal(expected, BrapiIndicators.Issuer(raw));

    private static OfficialIndicators Own(string ticker, string issuer, DateTimeOffset at, params (string Key, double Value)[] metrics)
    {
        var report = new OfficialIndicators(ticker, "Ações BR", "CVM+B3", at) { IssuerId = issuer, Name = "Synthetic SA" };
        foreach (var (key, value) in metrics) report.Add(key, value, "x", "own");
        return report;
    }

    private static ConsolidatedMarket? Answer(string ticker, FundamentusRow? provided, OfficialIndicators? own, string? cnpj = null, string category = "Ações BR") =>
        MarketEnrichment.Answer(ticker, category, provided is null ? null : new("brapi", Now, provided, "Synthetic", cnpj), own, Now, null);

    [Theory]
    [InlineData(0)]
    [InlineData(-3)] // an old report still says which company it is
    public void TheProviderDoesNotTakeTheIdentityFromTheReportOfCvm(int days)
    {
        var item = Answer("TEST3", None with { Pl = 10 }, Own("TEST3", B, Now.AddDays(days), ("pl", 12)), A)!;
        Assert.Equal((B, "conflict"), (item.Cnpj, item.IdentityStatus));
        Assert.Equal(10, item.Data.Pl);
        // The number of the provider stays where it came from, for the report to count.
        Assert.Equal(A, Assert.Single(item.Sources).Cnpj);
        Assert.Equal(days == 0, item.Checks["pl"].Values.ContainsKey("CVM+B3"));

        var agreed = Answer("TEST3", None with { Pl = 10 }, Own("TEST3", B, Now, ("pl", 12)), B)!;
        Assert.Equal((B, "single"), (agreed.Cnpj, agreed.IdentityStatus));
    }

    [Fact]
    public void TheReportCountsThePositionsByWhereTheIssuerCameFrom()
    {
        var report = ComparisonDays.Report([], [new("TEST3", "pinned", false), new("TEST4", "official", true), new("TEST5", "official", false),
            new("TEST6", "brapi", true), new("TEST7", "missing", false)])!;
        Assert.Empty(report.Indicators);
        var identity = report.Identity!;
        Assert.Equal((1, 2, 1, 0, 1), (identity.Pinned, identity.Official, identity.Brapi, identity.Page, identity.Missing));
        Assert.Equal(["TEST4", "TEST6"], identity.Divergent);
        // Before the first collection with it there is nothing to count, which is not zero.
        Assert.Null(ComparisonDays.Report([new("pl", "fundamentus", "TEST3", new(2026, 12, 1), 1)])!.Identity);
    }

    // The list of the portfolio

    [Fact]
    public void ThePositionHasTheProviderFirstAndTheCheckOfEachIndicator()
    {
        var own = Own("TEST3", B, Now, ("pl", 12), ("pvp", 2.02), ("lpa", 3), ("netIncome", 500));
        var row = Answer("TEST3", None with { Pl = 10, Pvp = 2, DividendYieldPct = 0 }, own, B)!.Position("TEST3", own);
        Assert.Equal((10d, 2d, 3d, 500d), (row.Metrics["pl"].Value, row.Metrics["pvp"].Value, row.Metrics["lpa"].Value, row.Metrics["netIncome"].Value));
        Assert.Equal(new Indicator(10, "x", "brapi", "reported"), row.Metrics["pl"]);
        Assert.Equal(("brapi", "divergent"), (row.Checks!["pl"].Selected, row.Checks["pl"].Status));
        Assert.Equal("consistent", row.Checks["pvp"].Status);
        Assert.Equal(("CVM+B3", "single"), (row.Checks["lpa"].Selected, row.Checks["lpa"].Status));
        Assert.Equal(("brapi+CVM+B3", B, "Synthetic SA"), (row.Source, row.IssuerId, row.Name));
        // Zero is a yield. The absent multiple has a reason and no number.
        Assert.Equal(0, row.Metrics["dividendYieldPct"].Value);
        Assert.False(row.Metrics.ContainsKey("evEbitda"));
        Assert.Equal(["ev_ebitda_unavailable"], row.Issues);
        // The report in memory is of everyone.
        Assert.Equal(12, own.Metrics["pl"].Value);
        Assert.Empty(own.Issues);
        Assert.Null(own.Checks);
    }

    [Fact]
    public void ThePositionWithOnlyOneOfTheTwo()
    {
        var provider = Answer("TEST3", None with { Pl = 10 }, null, A)!.Position("TEST3", null);
        Assert.Equal(("brapi", A, 10d, Now), (provider.Source, provider.IssuerId, provider.Metrics["pl"].Value, provider.CollectedAt));
        Assert.Equal(["dividend_yield_unavailable", "ev_ebitda_unavailable"], provider.Issues);

        var own = Own("TEST3", B, Now, ("pl", 12));
        var calculated = Answer("TEST3", null, own)!.Position("TEST3", own);
        Assert.Equal(("CVM+B3", 12d, "CVM+B3"), (calculated.Source, calculated.Metrics["pl"].Value, calculated.Checks!["pl"].Selected));

        Assert.Null(Answer("TEST3", null, null));
    }

    [Fact]
    public void WhatIsWithheldStaysWithheldInThePosition()
    {
        var own = Own("KLBN11", B, Now, ("pl", 9), ("pvp", 1));
        var row = Answer("KLBN11", (None with { Pl = 10, Pvp = 1 }).Withhold("KLBN11"), own)!.Position("KLBN11", own);
        Assert.False(row.Metrics.ContainsKey("pl"));
        Assert.Equal(1, row.Metrics["pvp"].Value);
        // Not a failure of a source, so not told as one.
        var bank = Answer("BBAS3", None with { DividendYieldPct = 5 }, null)!.Position("BBAS3", null);
        Assert.Empty(bank.Issues);
    }

    // The profile

    private sealed class Market(DynamicAssetProfilePayload profile) : IMarketDiscovery, IConsolidatedMarketReader, IOfficialIndicatorsReader, IRealEstateFundReader
    {
        public ConsolidatedMarket? Item;
        public FiiIndicators? Fund;
        public int FundReads;
        public bool IsBrapiTokenConfigured => true;
        public Task<DynamicAssetProfilePayload?> GetDynamicAssetProfileAsync(string ticker, CancellationToken ct) => Task.FromResult<DynamicAssetProfilePayload?>(profile);
        public Task<ConsolidatedMarket?> ReadAsync(string ticker, string? category, CancellationToken ct) => Task.FromResult(Item);
        public Task<OfficialIndicators?> Read(string ticker, string category, CancellationToken ct) => Task.FromResult<OfficialIndicators?>(null);
        Task<SourceReading<FiiReading>> IRealEstateFundReader.ReadAsync(string ticker, CancellationToken ct)
        {
            FundReads++;
            return Task.FromResult(Fund is null ? new SourceReading<FiiReading>(ReadingReasons.NotAvailable)
                : new FiiReading(ticker, null, null, null, null, null, "brapi", Now.ToString("O"), [], Fund, [], null, [], [], null));
        }
        public Task<List<ServerCorporateEvent>> ReadEventsAsync(string ticker, string range, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SearchResultItem>> GetUnifiedSearchAsync(string query, string? marketFilter, CancellationToken ct) => throw new NotSupportedException();
        public Task<object> GetCatalogAsync(string market, string? search, string? sector, int limit, int page, CancellationToken ct, string? cursor) =>
            throw new NotSupportedException();
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DynamicAssetProfilePayload Listed(string ticker, string category, double? pl = null, double? pvp = null, double? dy = null) =>
        new(ticker, "Synthetic", category, "Sector", "B3", "BRL", 10, null, [], null, null, dy, [],
            new(pl, pvp, null, null, null, null, null, dy), [], "yahoo", false, "2026-12-31");

    private static async Task<DynamicAssetProfilePayload> Profile(Market market, string ticker) =>
        (await new QueryAssetProfile(market, market, market, market, new Clock()).ExecuteAsync(ticker, default))!;

    [Fact]
    public async Task TheProfileOfAShareAnswersAsTheIndicatorsDo()
    {
        var market = new Market(Listed("TEST3", "Ações BR", pl: 50, pvp: 60, dy: 7))
        {
            Item = Answer("TEST3", None with { Pl = 10, DividendYieldPct = 4 }, Own("TEST3", B, Now, ("pl", 12), ("lpa", 3)), B)
        };
        var both = await Profile(market, "TEST3");
        Assert.Equal((10, 60, 3), (both.Fundamentals.Pl, both.Fundamentals.Pvp, both.Fundamentals.Lpa));
        Assert.Equal((4, 4), (both.Dy12m, both.Fundamentals.DividendYieldPct));
        Assert.Equal("yahoo+brapi+CVM+B3", both.Source);
        Assert.Equal(0, market.FundReads);

        // The own calculation that only checked is not the origin of anything.
        market.Item = Answer("TEST3", None with { Pl = 10 }, Own("TEST3", B, Now, ("pl", 12)), B);
        Assert.Equal("yahoo+brapi", (await Profile(market, "TEST3")).Source);

        market.Item = Answer("TEST3", null, Own("TEST3", B, Now, ("pl", 12)));
        var own = await Profile(market, "TEST3");
        Assert.Equal((12, 7, "yahoo+CVM+B3"), (own.Fundamentals.Pl, own.Dy12m, own.Source));

        market.Item = null;
        Assert.Equal(Listed("TEST3", "Ações BR", pl: 50, pvp: 60, dy: 7).Fundamentals, (await Profile(market, "TEST3")).Fundamentals);
    }

    [Fact]
    public async Task TheProfileKeepsWithheldWhatIsWithheld()
    {
        var market = new Market(Listed("KLBN11", "Ações BR", pl: 50))
        { Item = Answer("KLBN11", (None with { Pl = 10, Pvp = 2 }).Withhold("KLBN11"), Own("KLBN11", B, Now, ("pl", 9))) };
        var profile = await Profile(market, "KLBN11");
        Assert.Null(profile.Fundamentals.Pl);
        Assert.Equal(2, profile.Fundamentals.Pvp);
    }

    [Fact]
    public async Task TheFundTakesItsBookFromTheReadingOfTheFund()
    {
        var market = new Market(Listed("TEST11", "FIIs", pvp: 3))
        {
            Item = Answer("TEST11", None with { Pvp = 2, Vpa = 90, DividendYieldPct = 9 }, null, category: "FIIs"),
            Fund = new(null, 100, 110, 0.91, null, null, null, null)
        };
        var profile = await Profile(market, "TEST11");
        Assert.Equal((0.91, 110, 9), (profile.Fundamentals.Pvp, profile.Fundamentals.Vpa, profile.Fundamentals.DividendYieldPct));
        Assert.Equal("yahoo+brapi", profile.Source);

        // It does not wait for the table of the last day.
        market.Item = null;
        Assert.Equal((0.91, 110), ((await Profile(market, "TEST11")).Fundamentals.Pvp, (await Profile(market, "TEST11")).Fundamentals.Vpa));

        market.Fund = null;
        market.Item = Answer("TEST11", None with { Pvp = 2, Vpa = 90 }, null, category: "FIIs");
        profile = await Profile(market, "TEST11");
        Assert.Equal((2, 90), (profile.Fundamentals.Pvp, profile.Fundamentals.Vpa));

        market.Item = null;
        Assert.Equal((3, null), ((await Profile(market, "TEST11")).Fundamentals.Pvp, (await Profile(market, "TEST11")).Fundamentals.Vpa));
    }

    [Fact]
    public async Task TheProfileOfAFundHasTheYieldOfItsIndicatorsWhateverTheirAge()
    {
        var market = new Market(Listed("TEST11", "FIIs", dy: 7)) { Fund = new("2026-12-30", 100, 110, 0.91, 9.9, null, null, null) };
        market.Item = ConsolidatedMarket.WithFundYield(Answer("TEST11", None with { Pvp = 2 }, null, category: "FIIs")!, "TEST11",
            (await ((IRealEstateFundReader)market).ReadAsync("TEST11", default)).Value, null, Now);
        var profile = await Profile(market, "TEST11");
        Assert.Equal((9.9, 9.9, "2026-12-30"), (profile.Dy12m, profile.Fundamentals.DividendYieldPct, profile.DividendYieldOrigin!.ReferenceDate));
        Assert.Equal("yahoo+brapi", profile.Source);

        // The indicators of the ticker still answer the old one, so the profile does not differ.
        market.Item = MarketEnrichment.Answer("TEST11", "FIIs", new("brapi", Now.AddDays(-2), None with { Pvp = 2, DividendYieldPct = 5 }), null, Now, null);
        profile = await Profile(market, "TEST11");
        Assert.Equal((5, 5, 0.91), (profile.Dy12m, profile.Fundamentals.DividendYieldPct, profile.Fundamentals.Pvp));
        Assert.Null(profile.DividendYieldOrigin);

        market.Item = null;
        Assert.Equal((7, 7), ((await Profile(market, "TEST11")).Dy12m, (await Profile(market, "TEST11")).Fundamentals.DividendYieldPct));
    }

    [Theory]
    [InlineData("TEST", "Stocks EUA")]
    [InlineData("BTC", "Cripto")]
    public async Task WhatIsNotOfB3DoesNotChange(string ticker, string category)
    {
        var before = Listed(ticker, category, pl: 50, pvp: 3, dy: 1);
        var market = new Market(before) { Fund = new(null, 1, 1, 1, 1, 1, 1, 1) };
        Assert.Same(before, await Profile(market, ticker));
        Assert.Equal(0, market.FundReads);
    }
}
