using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PortfolioWidgetTests
{
    private const string Owner = "user@test.com", Route = "/api/v1/portfolio/widget";

    private sealed class Clock(string now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse(now, CultureInfo.InvariantCulture);
    }

    private sealed class Calendar(TradingSessions sessions) : ITradingCalendar
    {
        public Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct) => Task.FromResult(sessions);
    }

    private sealed class Quotes(Dictionary<string, LiveQuoteEntry>? quotes) : ILiveQuoteProvider
    {
        public List<string[]> Asked { get; } = [];
        public Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct)
        {
            Asked.Add(tickers);
            return quotes == null ? throw new HttpRequestException("synthetic")
                : Task.FromResult(quotes.Where(q => tickers.Contains(q.Key)).ToDictionary());
        }
        public Task<TradedCloses?> GetTradedClosesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct) => throw new NotSupportedException();
        public Task<CandleResponsePayload?> GetDailyHistoryAsync(string symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(IReadOnlyList<string> tickers, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(IReadOnlyList<string> tickers, CancellationToken ct) => throw new NotSupportedException();
        public Task<CorporateEventsBatch> GetCorporateEventsCoverageAsync(IReadOnlyList<string> tickers, CancellationToken ct, IReadOnlySet<string>? held = null) => throw new NotSupportedException();
    }

    private sealed class Book(Func<string, PortfolioSnapshot> read, WealthDailySeries? series = null) : IPortfolioOverview, IPortfolioReader
    {
        public List<string> Owners { get; } = [];
        public Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct) { Owners.Add(owner); return Task.FromResult(read(owner)); }
        public Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct) => Task.FromResult(series is null ? null : series with { OwnerId = owner });
        public Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
        public Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct) => throw new NotSupportedException();
        public bool IsConfigured => true;
        public Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct) => throw new NotSupportedException();
        public Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static PortfolioAsset Asset(string ticker, double quantity, double balance, string assetClass = "Ações BR", string owner = Owner) =>
        new(ticker, owner, ticker, ticker, assetClass, "", "BRL", quantity, 1, 1, 1, balance, balance);

    private static ConsolidatedDividendEntry Payment(string ticker, string date, double net, string status) =>
        new(ticker + date, date, "2026-12-01", ticker, "Ações BR", "Dividendo", 1, net, "BRL", 1, net, "synthetic", "", status);

    private static PortfolioSnapshot Snapshot(string owner, bool income = true, double peak = 2500)
    {
        List<PortfolioAsset> assets = [Asset("AAAA3", 100, 1000, owner: owner), Asset("BBBB4", 50, 1000, owner: owner), Asset("CDB", 1, 500, "Renda Fixa", owner)];
        var entries = income ? new List<ConsolidatedDividendEntry>
        {
            Payment("AAAA3", "2027-01-15", 30, "A Receber"), Payment("BBBB4", "2026-12-30", 12.345, "A Receber"),
            Payment("AAAA3", "2026-12-29", 7, "Pago"), Payment("AAAA3", "2026-12-28", 90, "Cancelado"), Payment("BBBB4", "2026-12-23", 5, "Pago")
        } : [];
        var summary = new PortfolioConsolidatedSummary(2500, 2500, 0, 0, null, [], "2026-12-29T20:00:00Z",
            DividendsSummary: new(0, 0, 0, 0, 0, [], [], entries, income ? 42.35 : 0))
        { WealthPeak = new(peak, "2026-12-15", false) };
        return new(owner, assets, [], [], [], [], [], "", summary, new(7, 7, 0, 3, 0, true, "current") { LastProjectionAt = DateTimeOffset.Parse("2026-12-29T20:00:00Z") });
    }

    private static WealthDailySeries Series() => new(Owner, 7, "2026-11-02", "2026-12-29",
        [new("2026-11-02", 1500, 0, false, false), new("2026-12-15", 2500, 0, true, false), new("2026-12-23", 2000, 0, false, false),
         new("2026-12-28", 2200, 0, false, false), new("2026-12-29", 2500, 0, false, false)]);

    private static LiveQuoteEntry Quote(string ticker, double price, double before, string trade) =>
        new(ticker, price, null, "BRL", "synthetic", trade) { Clock = new("synthetic", trade, "America/Sao_Paulo", "unknown", trade, before, true) };

    private static Dictionary<string, LiveQuoteEntry> Prices(string first, string second) => new()
    {
        ["AAAA3"] = Quote("AAAA3", 11, 10, first),
        ["BBBB4"] = Quote("BBBB4", 19, 20, second)
    };

    private sealed class Street(bool on = false) : IStreetModeReader
    {
        public bool On = on;
        public Task<bool?> IsOnAsync(string owner, CancellationToken ct) => Task.FromResult<bool?>(On);
    }

    private static async Task<PortfolioWidgetView> Read(string now, Dictionary<string, LiveQuoteEntry>? quotes, PortfolioSnapshot? book = null, WealthDailySeries? series = null)
    {
        var clock = new Clock(now);
        var reader = new Book(owner => book ?? Snapshot(owner), series ?? Series());
        return Assert.IsType<PortfolioWidgetView>(await new QueryPortfolioWidget(new(reader, null, reader, clock), new(reader), new(new Quotes(quotes), clock),
            new Calendar(TradingSessions.Fallback), new Street(), clock).ExecuteAsync(Owner, default));
    }

    private static string? Shown(PortfolioWidgetView view, string at) =>
        view.Cards.Where(c => string.CompareOrdinal(c.From, at) <= 0 && string.CompareOrdinal(at, c.To) < 0).MaxBy(c => c.Priority)?.Id;

    [Fact]
    public async Task InTheSessionTheDayIsLiveAndTheCardsTurnByTheClock()
    {
        var view = await Read("2026-12-30T15:00:00Z", Prices("2026-12-30T14:40:00Z", "2026-12-30T14:45:00Z"));
        Assert.Equal(new WidgetSession("open", "2026-12-30", "2026-12-30T21:00:00Z"), view.Session);
        Assert.Equal(("2026-12-30T14:45:00Z", 7), (view.AsOf, view.Revision));
        // 100 up in one, 50 down in the other, over 2500 with the fixed income.
        Assert.Equal(new WidgetDay("2026-12-30", 2, 50, "2026-12-29", false), view.Day);
        Assert.Equal((new WidgetMove("AAAA3", 10), new WidgetMove("BBBB4", -5)), (view.Movers!.Up, view.Movers.Down));
        Assert.Equal("agenda", Shown(view, "2026-12-30T12:00:00Z"));
        Assert.Equal("movers", Shown(view, "2026-12-30T13:00:00Z"));
        // 2550 is above the stored peak of 2500: two hours of it, then the income.
        Assert.Equal("peak", Shown(view, "2026-12-30T21:00:00Z"));
        Assert.Equal("income", Shown(view, "2026-12-30T23:00:00Z"));
        // The exchange is closed on December 31, and the device already knows it.
        Assert.Equal("week", Shown(view, "2026-12-31T15:00:00Z"));
    }

    [Fact]
    public async Task TheLineEndsNowAndTheNewPeakIsTheCurrentBalance()
    {
        var wealth = (await Read("2026-12-30T15:00:00Z", Prices("2026-12-30T14:40:00Z", "2026-12-30T14:45:00Z"))).Wealth!;
        Assert.Equal(["2026-12-15", "2026-12-23", "2026-12-28", "2026-12-29", "2026-12-30"], wealth.Series.Select(p => p.Date));
        Assert.Equal((2550d, true), (wealth.Series[^1].Brl, wealth.Series[0].Estimated));
        Assert.Equal((new WidgetPeak("2026-12-30", 2550), 0d, true), (wealth.Peak, wealth.FromPeakPct, wealth.IsNewPeak));

        var below = (await Read("2026-12-30T15:00:00Z", Prices("2026-12-30T14:40:00Z", "2026-12-30T14:45:00Z"), Snapshot(Owner, peak: 3000))).Wealth!;
        Assert.Equal((new WidgetPeak("2026-12-15", 3000), -15d, false), (below.Peak, below.FromPeakPct, below.IsNewPeak));
    }

    [Fact]
    public async Task TheIncomeIsTheOnePublishedAndTheNextPaymentIsTheNearest()
    {
        var view = await Read("2026-12-30T22:00:00Z", Prices("2026-12-30T20:55:00Z", "2026-12-30T20:55:00Z"));
        Assert.Equal(("closed", "2027-01-04T13:00:00Z"), (view.Session.State, view.Session.NextChangeAt));
        Assert.Equal((42.35, new WidgetPayment("BBBB4", "2026-12-30", 12.35)), (view.Income.UpcomingTotalBrl, view.Income.Next));
        Assert.Equal([new WidgetEvent("BBBB4", "payment", "2026-12-30", 12.35)], view.Income.Agenda);
    }

    [Fact]
    public async Task OnADayWithoutASessionTheDayAndTheWeekAreOfTheLastOne()
    {
        var view = await Read("2027-01-02T15:00:00Z", Prices("2026-12-30T20:55:00Z", "2026-12-30T20:55:00Z"));
        Assert.Equal(new WidgetSession("holiday", "2026-12-30", "2027-01-04T13:00:00Z"), view.Session);
        Assert.Equal("2026-12-30", view.Day!.Date);
        // From the close of the 23rd, the last session before that week: 2000 to 2500 in the series and 50 more now.
        Assert.Equal(new WidgetWeek("2026-12-23", 27.5, 550, 19.35), view.Week);
        Assert.Equal("week", Shown(view, "2027-01-02T15:00:00Z"));
    }

    [Fact]
    public async Task BeforeThePricesOfTheDayArriveTheLastSessionStays()
    {
        var view = await Read("2026-12-30T13:05:00Z", Prices("2026-12-29T20:55:00Z", "2026-12-29T20:55:00Z"));
        Assert.Equal(("open", "2026-12-30"), (view.Session.State, view.Session.TradingDate));
        Assert.Equal(("2026-12-29", "2026-12-28"), (view.Day!.Date, view.Day.BasisDate));
        Assert.Equal("2026-12-29T20:55:00Z", view.AsOf);
    }

    [Fact]
    public async Task WithoutPricesTheDayIsNullAndTheRestIsAnswered()
    {
        foreach (var quotes in new[] { null, new Dictionary<string, LiveQuoteEntry>() })
        {
            var view = await Read("2026-12-30T15:00:00Z", quotes);
            Assert.Null(view.Day);
            Assert.Null(view.Movers);
            Assert.Equal("2026-12-29T20:00:00Z", view.AsOf);
            Assert.Equal((2500d, false, "2026-12-29"), (view.Wealth!.BalanceBrl, view.Wealth.IsNewPeak, view.Wealth.Series[^1].Date));
            Assert.Equal("income", Shown(view, "2026-12-30T15:00:00Z"));
        }
    }

    [Fact]
    public async Task ACardWithoutDataIsNotInTheList()
    {
        var view = await Read("2026-12-30T15:00:00Z", [], Snapshot(Owner, income: false), new WealthDailySeries(Owner, 7, "2026-12-29", "2026-12-29", [new("2026-12-29", 2500, 0, false, false)]));
        Assert.Empty(view.Cards);
        Assert.Null(view.Week);
        Assert.Equal((0d, null), (view.Income.UpcomingTotalBrl, view.Income.Next));
    }

    private sealed class Provider(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            Asked.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(request.RequestUri.Query.EndsWith("2026", StringComparison.Ordinal) ? Recorded() : "{\"results\":[]}", Encoding.UTF8, "application/json")
            });
        }
        private static string Recorded([CallerFilePath] string source = "") =>
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", "market-calendar.2026.json"));
    }

    [Fact]
    public async Task TheCalendarIsAskedOnceAYearAndFallsBackWhenItFails()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var provider = new Provider(HttpStatusCode.OK);
        var calendar = new BrapiTradingCalendar(new(new StubHttpClientFactory(provider), new(cache, null), () => "test-key"), cache);
        var sessions = await calendar.ReadAsync(new(2026, 6, 1), default);
        Assert.Equal(16, sessions.On(new(2026, 2, 18))!.Open.Hour);
        Assert.Null(sessions.On(new(2026, 6, 4)));
        await calendar.ReadAsync(new(2026, 7, 1), default);
        Assert.Single(provider.Asked);
        // The next year is empty at the provider: it falls back, and is not asked again right away.
        Assert.Equal(new DateOnly(2027, 1, 4), (await calendar.ReadAsync(new(2026, 12, 30), default)).After(new(2026, 12, 30)).Date);
        await calendar.ReadAsync(new(2026, 12, 30), default);
        Assert.Equal(2, provider.Asked.Count);

        using var other = new MemoryCache(new MemoryCacheOptions());
        var down = new BrapiTradingCalendar(new(new StubHttpClientFactory(new Provider(HttpStatusCode.BadGateway)), new(other, null), () => "test-key"), other);
        Assert.Null((await down.ReadAsync(new(2026, 12, 30), default)).On(new(2026, 12, 31)));
    }

    private static WebApplicationFactory<Program> Host(Book book, IStreetModeReader? street = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
        builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IAccountStatus, ActiveAccount>();
            services.AddSingleton(street ?? new Street());
            services.AddSingleton<IPortfolioOverview>(book);
            services.AddSingleton<IPortfolioReader>(book);
            services.AddSingleton<ITradingCalendar>(new Calendar(TradingSessions.Fallback));
            services.AddSingleton<ILiveQuoteProvider>(new Quotes([]));
        });
    });

    private static HttpClient Client(WebApplicationFactory<Program> host, string? email)
    {
        var client = host.CreateClient();
        if (email != null) client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, false));
        return client;
    }

    [Fact]
    public async Task TheRouteRefusesTheWrongCallerBeforeAnythingIsRead()
    {
        var book = new Book(owner => Snapshot(owner), Series());
        using var host = Host(book);
        using var anonymous = Client(host, null);
        using var stranger = Client(host, "stranger@test.com");
        using var user = Client(host, Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(Route + "?ownerId=admin@test.com")).StatusCode);
        Assert.Empty(book.Owners);
    }

    [Fact]
    public async Task TheAnswerIsConfirmedByItsTagAndNeverForAnotherHolder()
    {
        using var host = Host(new Book(owner => Snapshot(owner), Series()));
        using var user = Client(host, Owner);
        using var first = await user.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl is { Private: true, NoCache: true });
        Assert.Contains("Authorization", first.Headers.Vary);
        var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["locked", "asOf", "revision", "session", "day", "week", "wealth", "movers", "income", "cards"], body.EnumerateObject().Select(p => p.Name));
        Assert.False(body.GetProperty("locked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("day").ValueKind);

        user.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag!);
        using var same = await user.GetAsync(Route);
        Assert.Equal((HttpStatusCode.NotModified, ""), (same.StatusCode, await same.Content.ReadAsStringAsync()));
        using var other = Client(host, "admin@test.com");
        other.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag!);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(Route)).StatusCode);
    }

    [Fact]
    public async Task WithTheStreetModeOnOnlyTheLockIsAnsweredAndThePortfolioIsNotRead()
    {
        var (book, street) = (new Book(owner => Snapshot(owner), Series()), new Street(true));
        using var host = Host(book, street);
        using var user = Client(host, Owner);
        using var first = await user.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl is { Private: true, NoCache: true });
        Assert.Contains("Authorization", first.Headers.Vary);
        var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["locked", "asOf"], body.EnumerateObject().Select(p => p.Name));
        Assert.True(body.GetProperty("locked").GetBoolean());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", body.GetProperty("asOf").GetString());

        // A second later it is still the same answer.
        await Task.Delay(1100);
        user.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag!);
        using var same = await user.GetAsync(Route);
        Assert.Equal((HttpStatusCode.NotModified, ""), (same.StatusCode, await same.Content.ReadAsStringAsync()));
        using var other = Client(host, "admin@test.com");
        other.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag!);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(Route)).StatusCode);
        Assert.Empty(book.Owners);

        // Turned off, the tag of the lock no longer confirms anything.
        street.On = false;
        using var back = await user.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.NotEqual(first.Headers.ETag, back.Headers.ETag);
        Assert.NotEmpty(book.Owners);
    }

    private sealed class Lines : ILogger<NamedStreetModeReader>
    {
        public readonly List<string> Text = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => Text.Add(format(state, error));
    }

    [Fact]
    public async Task AStreetModeThatCannotBeReadIsAnOutageAndIsAskedAgain()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
        var (down, log, book) = (new RefusedFirestore(), new Lines(), new Book(owner => Snapshot(owner), Series()));
        var reader = new NamedStreetModeReader(new NamedAlertStore(down.Db), cache, log);
        using var host = Host(book, reader);
        using var user = Client(host, Owner);
        for (var i = 1; i <= 2; i++)
        {
            using var answer = await user.GetAsync(Route);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
            Assert.True(answer.Headers.CacheControl is { NoStore: true });
            Assert.Null(answer.Headers.ETag);
            Assert.Equal("""{"error":"Modo rua temporariamente indisponível."}""", JsonSerializer.Serialize(
                JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Assert.Equal(i, down.Asked);
        }
        Assert.Empty(book.Owners);
        Assert.Equal(["Modo rua não lido. RpcException", "Modo rua não lido. RpcException"], log.Text);

        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => reader.IsOnAsync(Owner, gone.Token));
    }

    [Fact]
    public async Task AnOutageOfTheStoreIsNotAnEmptyPortfolio()
    {
        using var host = Host(new Book(_ => throw new FirestoreUnavailableException("synthetic")));
        using var user = Client(host, Owner);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await user.GetAsync(Route)).StatusCode);
    }
}
