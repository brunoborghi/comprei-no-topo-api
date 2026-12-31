using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The options of an asset, from the recorded answers of the provider and from synthetic ones for what they do not have.
public sealed class BrapiOptionsReaderTests : IDisposable
{
    private const string Expirations = "options/expirations", Rank = "options/iv-rank", Chain = "options/chain", Analytics = "options/analytics";
    private static readonly DateOnly Expiration = new(2027, 1, 15);

    private readonly List<MemoryCache> _caches = [];
    private readonly InMemorySharedMarketRepository _repo = new();
    private readonly Clock _clock = new();
    private readonly Net _net = new();
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    /// Wednesday, noon in Brasília. The recorded answers are of the session before.
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// A route without an answer is a 404, as the provider gives for what it does not know.
    private sealed class Net : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Dictionary<string, string> Answers { get; } = [];
        /// The body that comes with a 404.
        public Dictionary<string, string> Missing { get; } = [];
        public HashSet<string> Down { get; } = [];
        public string[] Asked { get { lock (_asked) return [.. _asked]; } }
        public void Forget() { lock (_asked) _asked.Clear(); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_asked) _asked.Add(request.RequestUri!.PathAndQuery["/api/v2/".Length..]);
            var route = request.RequestUri.AbsolutePath["/api/v2/".Length..];
            if (Down.Contains(route)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            return Task.FromResult(Answers.TryGetValue(route, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(Missing.GetValueOrDefault(route, ""), Encoding.UTF8, "application/json") });
        }
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    /// Each call is a new process: only the repository is shared.
    private BrapiOptionsReader Instance()
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1000 });
        _caches.Add(cache);
        return new(new(new StubHttpClientFactory(_net), new(cache, _repo), () => "test-key"), cache, _repo, clock: _clock);
    }

    private void Listed()
    {
        _net.Answers[Expirations] = Recorded("options-expirations.PETR4");
        _net.Answers[Rank] = Recorded("options-iv-rank.PETR4");
        _net.Answers[Chain] = Recorded("options-chain.PETR4");
        _net.Answers[Analytics] = Recorded("options-analytics.PETR4");
    }

    private void Synthetic(string series, string analytics)
    {
        _net.Answers[Expirations] = """{"underlying":"TEST3","expirations":["2027-01-15"]}""";
        _net.Answers[Chain] = $$"""{"expirationDate":"2027-01-15","date":"2026-12-29","series":[{{series}}]}""";
        _net.Answers[Analytics] = $$"""{"expirationDate":"2027-01-15","date":"2026-12-29","analytics":[{{analytics}}]}""";
    }

    private static T Read<T>(SourceReading<T> reading) where T : class
    {
        Assert.Null(reading.Reason);
        return reading.Value!;
    }

    [Fact]
    public async Task TheAssetHasItsExpirationsAndTheRankOfTheVolatilityFromZeroToAHundred()
    {
        Listed();
        var options = Read(await Instance().ReadAsync("petr4.sa", default));
        Assert.True(options is { Ticker: "PETR4", ReferenceDate: "2026-12-29", UnderlyingPrice: null, Source: "brapi", Reasons.Count: 0 });
        Assert.Equal((28, "2026-12-30"), (options.Expirations.Count, options.Expirations[0]));
        Assert.Equal(new OptionVolatilityRank("2026-12-29", 27.39, 26.73, 10.57, 247), options.IvRank);
        Assert.Equal(["options/expirations?underlying=PETR4", "options/iv-rank?underlying=PETR4"], _net.Asked);
    }

    [Fact]
    public async Task AnAssetWithoutOptionsSaysSoAndCostsOneRequest()
    {
        var reader = Instance();
        var options = Read(await reader.ReadAsync("TEST11", default));
        Assert.Equal([ReadingReasons.NoOptions], options.Reasons);
        Assert.Empty(options.Expirations);
        Assert.Null(options.IvRank);
        Assert.Equal(ReadingReasons.NotApplicable, (await reader.ReadChainAsync("TEST11", Expiration, null, default)).Reason);
        await reader.ReadAsync("TEST11", default);
        Assert.Single(_net.Asked);
    }

    [Fact]
    public async Task TheRecordedAssetWithoutOptionsAnswersAnEmptyListAndCostsOneRequest()
    {
        // The list of expirations is a 200 without any, and only the chain is a 404. The rank would be a row without numbers.
        _net.Answers[Expirations] = Recorded("options-expirations.sem-opcoes");
        _net.Answers[Rank] = Recorded("options-iv-rank.sem-opcoes");
        _net.Missing[Chain] = Recorded("options-chain.sem-opcoes");
        var reader = Instance();
        var options = Read(await reader.ReadAsync("MXRF11", default));
        Assert.True(options is { Ticker: "MXRF11", ReferenceDate: null, Expirations.Count: 0, IvRank: null });
        Assert.Equal([ReadingReasons.NoOptions], options.Reasons);
        Assert.Equal(ReadingReasons.NotApplicable, (await reader.ReadChainAsync("MXRF11", Expiration, null, default)).Reason);
        Assert.Equal(["options/expirations?underlying=MXRF11"], _net.Asked);
    }

    [Fact]
    public async Task TheRecordedRefusalOfAChainAndTheRankWithoutNumbersAreAbsent()
    {
        // As if the list still had an expiration the chain no longer has.
        _net.Answers[Expirations] = """{"underlying":"MXRF11","expirations":["2027-01-15"]}""";
        _net.Answers[Rank] = Recorded("options-iv-rank.sem-opcoes");
        _net.Missing[Chain] = Recorded("options-chain.sem-opcoes");
        var reader = Instance();
        var options = Read(await reader.ReadAsync("MXRF11", default));
        Assert.Null(options.IvRank);
        Assert.Equal([ReadingReasons.NotAvailable], options.Reasons);
        Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadChainAsync("MXRF11", Expiration, null, default)).Reason);
    }

    [Fact]
    public async Task ARankTheSourceDoesNotHaveIsAbsentAndNotZero()
    {
        Listed();
        _net.Answers[Rank] = """{"results":[{"underlying":"PETR4","date":null,"iv":null,"ivRank":null,"ivPercentile":null,"windowDays":3,"reason":"insufficient_history"}]}""";
        var options = Read(await Instance().ReadAsync("PETR4", default));
        Assert.Null(options.IvRank);
        Assert.Null(options.ReferenceDate);
        Assert.Equal([ReadingReasons.NotAvailable], options.Reasons);
        Assert.Equal(28, options.Expirations.Count);
    }

    [Fact]
    public async Task TheChainHasThePricesAndTheGreeksOfTheSameSession()
    {
        Listed();
        var chain = Read(await Instance().ReadChainAsync("PETR4", Expiration, null, default));
        Assert.True(chain is { Ticker: "PETR4", Expiration: "2027-01-15", ReferenceDate: "2026-12-29", UnderlyingPrice: 42.11, Source: "brapi", Reasons.Count: 0, Series.Count: 32 });
        Assert.Equal(chain.Series.Select(s => s.Strike).Order(), chain.Series.Select(s => s.Strike));
        Assert.Equal(new OptionSeries("PETRA201", "call", "european", 16.69, 25.55, null, null, 1, 1000, 32400, 176.52587, 0.9958126, 0.0007693591, -4.378378, 0.11216671),
            chain.Series[0]);
        // The analytics may be a session behind, so that its date is the one asked of the chain.
        Assert.Contains("options/analytics?underlying=PETR4&expirationDate=2027-01-15&limit=500", _net.Asked);
        Assert.Contains("options/chain?underlying=PETR4&expirationDate=2027-01-15&date=2026-12-29", _net.Asked);
    }

    [Fact]
    public async Task ASeriesWithoutVolatilityKeepsThePriceAndHasNoGreeks()
    {
        Listed();
        var series = Read(await Instance().ReadChainAsync("PETR4", Expiration, "call", default)).Series.Single(s => s.Symbol == "PETRA222");
        Assert.True(series is
        {
            Close: 23.93, Bid: 20, Ask: null, Trades: 5, OpenInterest: 114900,
            ImpliedVolatilityPct: null, Delta: null, Gamma: null, Theta: null, Vega: null
        });
    }

    [Fact]
    public async Task TheTradesOfAnOlderSessionAreNotShownAsOfThisOne()
    {
        // Recorded: the source repeats in the chain of the 29th what this series traded on the 22nd.
        Listed();
        var chain = Read(await Instance().ReadChainAsync("PETR4", Expiration, null, default));
        Assert.True(chain.Series.Single(s => s.Symbol == "PETRA206") is { Strike: 17.19, OpenInterest: 7100, Close: null, Bid: null, Ask: null, Trades: null, Volume: null });
        Assert.Equal((17, 15), (chain.Series.Count(s => s.Close is not null), chain.Series.Count(s => s.Close is null)));
    }

    [Fact]
    public async Task BothSidesComeInTheSameRequests()
    {
        Listed();
        var reader = Instance();
        var calls = Read(await reader.ReadChainAsync("PETR4", Expiration, "call", default)).Series;
        var asked = _net.Asked.Length;
        var puts = Read(await reader.ReadChainAsync("PETR4", Expiration, "put", default)).Series;
        Assert.Equal((27, 5), (calls.Count, puts.Count));
        Assert.All(puts, s => Assert.Equal("put", s.Side));
        Assert.Equal(asked, _net.Asked.Length);
        Assert.Equal(2, _net.Asked.Count(a => a.StartsWith(Chain, StringComparison.Ordinal) || a.StartsWith(Analytics, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnExpirationTheAssetDoesNotHaveCostsNothingMore()
    {
        Listed();
        var reader = Instance();
        await reader.ReadAsync("PETR4", default);
        _net.Forget();
        for (var day = 1; day <= 14; day++)
            if (day != 8) Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadChainAsync("PETR4", new(2027, 1, day), null, default)).Reason);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task WhatIsMissingOrOutOfFormIsAbsentAndDoesNotTakeTheChainDown()
    {
        Synthetic("""{"symbol":"TESTA20","side":"CALL"},{"side":"put","strike":1},{"symbol":"TESTX1","side":"both"},{"symbol":"TESTM10","side":"put","strike":10,"close":0.5,"bid":0,"ask":0.6}""",
            """{"symbol":"TESTM10","impliedVolatility":0,"delta":-0.4,"nullReason":null},{"delta":1}""");
        var series = Read(await Instance().ReadChainAsync("TEST3", Expiration, null, default)).Series;
        Assert.Equal(["TESTM10", "TESTA20"], series.Select(s => s.Symbol));
        Assert.True(series[0] is { Close: 0.5, Bid: null, Ask: 0.6, ImpliedVolatilityPct: null, Delta: -0.4, Gamma: null });
        Assert.True(series[1] is { Side: "call", Strike: null, Close: null, OpenInterest: null });
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"underlying":"TEST3","expirations":"none"}""")]
    [InlineData("<html>")]
    public async Task AnUnexpectedFormIsNotAvailable(string body)
    {
        _net.Answers[Expirations] = body;
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance().ReadAsync("TEST3", default)).Reason);
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance().ReadChainAsync("TEST3", Expiration, null, default)).Reason);
    }

    [Fact]
    public async Task WithoutQuotaNothingLeavesAndTheReasonIsGiven()
    {
        Listed();
        _repo.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(45_000, 500_000, DateTimeOffset.UtcNow) };
        var reader = Instance();
        Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadAsync("PETR4", default)).Reason);
        Assert.Equal(ReadingReasons.NotAvailable, (await reader.ReadChainAsync("PETR4", Expiration, null, default)).Reason);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task WithoutTheAnalyticsTheSeriesComeWithoutPriceAndOnlyItIsAskedAgain()
    {
        Listed();
        _net.Down.Add(Analytics);
        var reader = Instance();
        var partial = Read(await reader.ReadChainAsync("PETR4", Expiration, null, default));
        Assert.Equal([ReadingReasons.NotAvailable], partial.Reasons);
        Assert.Equal(32, partial.Series.Count);
        Assert.All(partial.Series, s => Assert.True(s is { OpenInterest: not null, Close: null, ImpliedVolatilityPct: null }));

        _net.Down.Clear();
        _net.Forget();
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        Assert.Empty(_net.Asked);
        _clock.Now += TimeSpan.FromMinutes(16);
        Assert.Empty(Read(await reader.ReadChainAsync("PETR4", Expiration, null, default)).Reasons);
        Assert.Equal(["options/analytics?underlying=PETR4&expirationDate=2027-01-15&date=2026-12-29&limit=500"], _net.Asked);
    }

    [Fact]
    public async Task GreeksOfAnotherSessionAreNotJoinedToTheChain()
    {
        Synthetic("""{"symbol":"TESTA20","side":"call","strike":20,"close":1.5,"openInterest":10}""", """{"symbol":"TESTA20","impliedVolatility":0.3}""");
        _net.Answers[Analytics] = _net.Answers[Analytics].Replace("2026-12-29", "2026-12-28", StringComparison.Ordinal);
        var chain = Read(await Instance().ReadChainAsync("TEST3", Expiration, null, default));
        Assert.Equal([ReadingReasons.NotAvailable], chain.Reasons);
        Assert.True(Assert.Single(chain.Series) is { OpenInterest: 10, Close: null, ImpliedVolatilityPct: null });
    }

    [Fact]
    public async Task AnAnalyticsCutAtItsLimitSaysThatSomethingIsMissing()
    {
        string Rows(Func<int, string> row, int count) => string.Join(',', Enumerable.Range(1, count).Select(row));
        Synthetic(Rows(i => $$"""{"symbol":"TESTA{{i}}","side":"call","strike":{{i}},"close":1}""", 501), Rows(i => $$"""{"symbol":"TESTA{{i}}","impliedVolatility":0.3}""", 500));
        var chain = Read(await Instance().ReadChainAsync("TEST3", Expiration, null, default));
        Assert.Equal([ReadingReasons.NotAvailable], chain.Reasons);
        Assert.Equal((501, 500), (chain.Series.Count, chain.Series.Count(s => s.Close is not null)));
    }

    [Fact]
    public async Task ItIsKeptUntilTheCloseOfTheNextSessionInEveryProcess()
    {
        Listed();
        await Instance().ReadChainAsync("PETR4", Expiration, null, default);
        await Instance().ReadAsync("PETR4", default);
        var asked = _net.Asked.Length;
        Assert.Equal(4, asked);
        // 21:29 in Brasília.
        _clock.Now = new(2026, 12, 31, 0, 29, 0, TimeSpan.Zero);
        await Instance().ReadChainAsync("PETR4", Expiration, null, default);
        await Instance().ReadAsync("PETR4", default);
        Assert.Equal(asked, _net.Asked.Length);
        _clock.Now += TimeSpan.FromMinutes(2);
        await Instance().ReadChainAsync("PETR4", Expiration, null, default);
        Assert.Equal(asked * 2, _net.Asked.Length);
    }

    [Fact]
    public async Task ASessionTheSourceHasNotPublishedYetIsAskedAgainAtNoonAndNoSooner()
    {
        Listed();
        // 21:31 of the 30th, with the source still at the 29th.
        _clock.Now = new(2026, 12, 31, 0, 31, 0, TimeSpan.Zero);
        var reader = Instance();
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        _net.Forget();
        _clock.Now = new(2026, 12, 31, 14, 59, 0, TimeSpan.Zero);
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        Assert.Empty(_net.Asked);
        _clock.Now = new(2026, 12, 31, 15, 1, 0, TimeSpan.Zero);
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        // The expirations have no session: they wait for the close.
        Assert.Equal(3, _net.Asked.Length);
        _net.Forget();
        _clock.Now = new(2027, 1, 1, 0, 29, 0, TimeSpan.Zero);
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task ASourceThatStopsAnsweringLeavesWhatWasKnownWithItsDate()
    {
        Listed();
        await Instance().ReadChainAsync("PETR4", Expiration, null, default);
        _clock.Now += TimeSpan.FromDays(1);
        foreach (var route in new[] { Expirations, Rank, Chain, Analytics }) _net.Down.Add(route);
        var reader = Instance();
        var chain = Read(await reader.ReadChainAsync("PETR4", Expiration, null, default));
        Assert.Equal(("2026-12-29", 32), (chain.ReferenceDate, chain.Series.Count));
        // The expiration of the day before is over.
        Assert.Equal("2027-01-08", Read(await reader.ReadAsync("PETR4", default)).Expirations[0]);
        _net.Forget();
        await reader.ReadChainAsync("PETR4", Expiration, null, default);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task ManyReadersAtOnceCostOneCollection()
    {
        Listed();
        var reader = Instance();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (Task)reader.ReadChainAsync("PETR4", Expiration, i % 2 == 0 ? "call" : "put", default)));
        Assert.Equal(4, _net.Asked.Length);
    }

    [Fact]
    public async Task TheCallerThatGivesUpIsTheOnlyFailureThatThrows()
    {
        Listed();
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Instance().ReadAsync("PETR4", gone.Token));
    }
}
