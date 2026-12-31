using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The typed client over the answers recorded from the provider, and what it does when the provider fails.
public sealed class BrapiClientTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private const string None = "{\"results\":[]}";
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose() => _cache.Dispose();

    private sealed class Provider(Func<Uri, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private readonly List<(Uri Uri, AuthenticationHeaderValue? Key)> _asked = [];
        public (Uri Uri, AuthenticationHeaderValue? Key)[] Asked { get { lock (_asked) return [.. _asked]; } }
        public string[][] Batches => [.. Asked.Select(a => Uri.UnescapeDataString(a.Uri.Query).Split("symbols=")[1].Split('&')[0].Split(','))];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int turn;
            lock (_asked) { _asked.Add((request.RequestUri!, request.Headers.Authorization)); turn = _asked.Count; }
            var response = answer(request.RequestUri!, turn);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private BrapiClient Client(HttpMessageHandler provider, InMemorySharedMarketRepository? repo = null, string? key = "test-key") =>
        new(new StubHttpClientFactory(provider), new(_cache, repo), () => key);

    private BrapiClient Answering(string recorded) => Client(new Provider((_, _) => Json(Recorded(recorded))));

    [Fact]
    public async Task ManyTickersGoInBatchesOfTwentyAndEachBatchCountsOnce()
    {
        var provider = new Provider((_, _) => Json(None));
        var repo = new InMemorySharedMarketRepository();
        var tickers = Enumerable.Range(0, 45).Select(i => $"T{(char)('A' + i / 26)}S{(char)('A' + i % 26)}3").ToArray();
        // The same ticker as Yahoo writes it is not asked twice.
        var batch = await Client(provider, repo).QuotesAsync([.. tickers, tickers[0] + ".SA"], default);
        Assert.Equal([5, 20, 20], provider.Batches.Select(b => b.Length).Order());
        Assert.Equal(tickers.Order(), provider.Batches.SelectMany(b => b).Order());
        Assert.Equal((3, 3), (repo.Spend!.Sent, repo.Spend.Quotes));
        Assert.Empty(batch.Rows);
        Assert.Empty(batch.Failed);
    }

    [Fact]
    public async Task ABatchThatFailedIsToldApartFromATickerTheProviderDoesNotKnow()
    {
        var provider = new Provider((uri, _) => uri.Query.Contains("BAD", StringComparison.Ordinal)
            ? Json("{\"error\":true}", HttpStatusCode.BadRequest)
            : uri.Query.Contains("NONE", StringComparison.Ordinal) ? Json("{\"error\":true}", HttpStatusCode.NotFound) : Json(Recorded("stocks-quote.PETR4")));
        var client = Client(provider);
        async Task<BrapiReply<IReadOnlyList<int>>> Ask(string[] symbols)
        {
            var one = await client.QuotesAsync(symbols, default);
            return one.Failed.Count > 0 ? new(BrapiOutcome.Failed) : new(BrapiOutcome.Answered, [one.Rows.Count]);
        }
        var batch = await BrapiBatcher.RunAsync<int>(["PETR4", "BAD3", "NONE3"], Ask, size: 1);
        Assert.Equal([1, 0], batch.Rows);
        Assert.Equal(["BAD3"], batch.Failed);
        Assert.Equal(3, provider.Asked.Length); // neither refusal is repeated
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 2)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.BadGateway, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    public async Task OnlyAnOutageIsRepeatedOnceAndEachAttemptCountsThroughTheHostPipeline(HttpStatusCode status, int sent)
    {
        using var provider = new Provider((_, _) => Json("{\"error\":true}", status));
        await using var host = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddHttpClient(BrapiClient.Upstream).ConfigurePrimaryHttpMessageHandler(() => provider)));
        var repo = new InMemorySharedMarketRepository();
        var client = new BrapiClient(host.Services.GetRequiredService<IHttpClientFactory>(), new(_cache, repo), () => "test-key");
        var batch = await client.QuotesAsync(["PETR4"], default);
        Assert.Equal(["PETR4"], batch.Failed);
        Assert.Equal(sent, provider.Asked.Length);
        Assert.Equal(sent, repo.Spend!.Sent);
        Assert.Equal(status == HttpStatusCode.TooManyRequests, client.Budget.Paused(true));
    }

    [Fact]
    public async Task TheRepetitionAnswers()
    {
        var provider = new Provider((_, turn) => turn == 1
            ? Json("{}", HttpStatusCode.ServiceUnavailable) : Json(Recorded("stocks-quote.PETR4")));
        Assert.Equal("PETR4", Assert.Single((await Client(provider).QuotesAsync(["PETR4"], default)).Rows).Symbol);
    }

    [Fact]
    public async Task WithoutTheKeyOrInAPauseNothingLeaves()
    {
        var provider = new Provider((_, _) =>
        {
            var refused = Json("{}", HttpStatusCode.TooManyRequests);
            refused.Headers.RetryAfter = new(TimeSpan.FromHours(1));
            return refused;
        });
        Assert.Equal(["PETR4"], (await Client(provider, key: null).QuotesAsync(["PETR4"], default)).Failed);
        Assert.Empty(provider.Asked);
        var client = Client(provider);
        await client.QuotesAsync(["PETR4"], default);
        await client.DividendsAsync(["PETR4"], null, default);
        Assert.Single(provider.Asked);
        // The public routes have a limit of their own.
        Assert.False(client.Budget.Paused(false));
    }

    [Fact]
    public async Task TheKeyGoesOnlyInTheHeaderAndOnlyToTheRoutesThatNeedIt()
    {
        var provider = new Provider((uri, _) => Json(uri.AbsolutePath.EndsWith("/usage", StringComparison.Ordinal)
            ? "{\"usage\":{\"planLimit\":500000,\"currentUsage\":7,\"remainingUsage\":499993}}" : None));
        var repo = new InMemorySharedMarketRepository();
        var client = Client(provider, repo);
        await client.TickersAsync(default);
        await client.RenamesAsync(null, default);
        await client.CoverageAsync(["PETR4"], default);
        await client.CalendarAsync(2026, default);
        await client.MarketStatusAsync(default);
        Assert.All(provider.Asked, a => Assert.Null(a.Key));
        Assert.Equal(499993, (await client.AccountUsageAsync(default)).Value!.RemainingUsage);
        Assert.Null(repo.Spend); // none of these is counted by the provider
        await client.QuotesAsync(["PETR4"], default);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "test-key"), provider.Asked[^1].Key);
        Assert.Equal(1, repo.Spend!.Sent);
        Assert.All(provider.Asked, a => Assert.DoesNotContain("test-key", a.Uri.AbsoluteUri, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCatalogIsReadToTheLastPageAndHalfOfItIsAFailure()
    {
        static string Page(int page, bool more) => $"{{\"results\":[{{\"symbol\":\"TST{page}3\"}}],\"pagination\":{{\"page\":{page}," +
            $"\"limit\":2000,\"totalItems\":2,\"totalPages\":2,\"hasNextPage\":{(more ? "true" : "false")}}}}}";
        var whole = await Client(new Provider((_, turn) => Json(Page(turn, turn == 1)))).TickersAsync(default);
        Assert.Equal(["TST13", "TST23"], whole.Value!.Select(t => t.Symbol));
        var half = await Client(new Provider((_, turn) => turn == 1 ? Json(Page(1, true)) : Json("{}", HttpStatusCode.BadRequest))).TickersAsync(default);
        Assert.Equal((BrapiOutcome.Failed, 400), (half.Outcome, half.Status));
        Assert.Null(half.Value);
    }

    [Fact]
    public async Task TheCallersCancellationIsNotAFailureOfTheSource()
    {
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Answering("stocks-quote.PETR4").QuotesAsync(["PETR4"], gone.Token));
    }

    [Fact]
    public async Task AnUnreadableAnswerIsAFailure() =>
        Assert.Equal(["PETR4"], (await Client(new Provider((_, _) => Json("<html>"))).QuotesAsync(["PETR4"], default)).Failed);

    [Fact]
    public async Task TheRecordedAnswersAreRead()
    {
        var quotes = (await Answering("stocks-quote.lote").QuotesAsync(["PETR4", "VALE3", "ITUB4", "MGLU3"], default)).Rows;
        Assert.Equal(4, quotes.Count);
        Assert.All(quotes, q => Assert.True(q.Data is { RegularMarketPrice: > 0, RegularMarketPreviousClose: > 0, RegularMarketTime: not null }));

        var bars = Assert.Single((await Answering("stocks-historical.PETR4").HistoryAsync(["PETR4"], "5d", "1d", true, default)).Rows).Data!;
        Assert.Equal("1d", bars.UsedInterval);
        Assert.All(bars.HistoricalDataPrice!, b => Assert.True(b is { Close: > 0, AdjustedClose: > 0, RawClose: > 0, Date: > 1_000_000_000 }));

        var income = Assert.Single((await Answering("stocks-dividends.ITUB4").DividendsAsync(["ITUB4"], null, default)).Rows).Data!;
        Assert.All(income.CashDividends!, d => Assert.True(d is { Rate: > 0, RawRate: > 0 } && BrapiDay.Of(d.LastDatePrior) is not null));
        Assert.Contains(income.StockDividends!, s => s is { Label: "BONIFICACAO", Factor: 1.1, CompleteFactor: "1,1 para 1" });

        var fund = (await Answering("fii-dividends.MXRF11").RealEstateDividendsAsync(["MXRF11"], new(2016, 1, 1), default)).Rows;
        Assert.All(fund, d => Assert.True(d is { Symbol: "MXRF11", Label: "RENDIMENTO", RawRate: > 0 } && BrapiDay.Of(d.PaymentDate) is not null));
        // A fund in the wrong route is refused by the provider, never read as a fund without income.
        Assert.Equal(["MXRF11"], (await Client(new Provider((_, _) => Json(Recorded("funds-dividends.MXRF11"), HttpStatusCode.BadRequest)))
            .FundDividendsAsync(["MXRF11"], null, default)).Failed);

        Assert.Contains((await Answering("tickers.PETR4").TickersAsync(default)).Value!, t => t is
        { Symbol: "PETR4", SubType: "stock", IsActive: true, B3Classification.Sector: not null, LogoUrl: "https://icons.brapi.dev/icons/PETR4.svg" });
        var coverage = (await Answering("tickers-coverage.teste").CoverageAsync(["PETR4", "MXRF11"], default)).Rows;
        Assert.Equal("fii", coverage.Single(c => c.Symbol == "MXRF11").SubType);
        Assert.Contains((await Answering("market-calendar.2026").CalendarAsync(2026, default)).Value!,
            d => d is { Date: "2026-02-18", Type: "partial_session", SessionStart: "13:00" });
        Assert.NotNull((await Answering("market-status.b3").MarketStatusAsync(default)).Value!.IsTradingDay);

        Assert.True(Assert.Single((await Answering("stocks-statistics.PETR4").StatisticsAsync(["PETR4"], default)).Rows).Data is
        { TrailingPE: > 0, PriceToBook: > 0, DividendYield: > 0 and < 1 });
        Assert.InRange(Assert.Single((await Answering("stocks-financial-data.PETR4").FinancialDataAsync(["PETR4"], default)).Rows).Data!.ReturnOnEquity!.Value, 0, 1);
        Assert.NotNull(Assert.Single((await Answering("stocks-profile.PETR4").ProfilesAsync(["PETR4"], default)).Rows).Data!.Sector);
        Assert.Equal("33000167000101", Assert.Single((await Answering("stocks-profile.PETR4").ProfilesAsync(["PETR4"], default)).Rows).Data!.Cnpj);
        Assert.True(Assert.Single((await Answering("treasury-indicators.selic-2031").TreasuryAsync(["tesouro-selic-01032031"], default)).Rows) is
        { Indexer: "selic", BuyPrice: > 0, MaturityDate: "2031-03-01" });
    }

    [Fact]
    public async Task TheBondsAreAskedInLowerCase()
    {
        var provider = new Provider((_, _) => Json(None));
        await Client(provider).TreasuryAsync(["TESOURO-SELIC-01032031"], default);
        Assert.Equal(["tesouro-selic-01032031"], Assert.Single(provider.Batches));
    }
}
