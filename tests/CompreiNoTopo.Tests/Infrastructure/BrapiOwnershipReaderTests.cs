using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Who owns a company and what its administrators bought and sold. The answers about PETR4 and MGLU3, public test tickers, are the
// recorded ones; every other company is synthetic.
public sealed class BrapiOwnershipReaderTests : IDisposable
{
    private const string Trades = "stocks/insider-transactions", Holders = "stocks/shareholders";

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

    /// A route without an answer is a 404, as the provider gives for a company it does not know.
    private sealed class Net : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Dictionary<string, Func<int, string>> Answers { get; } = [];
        public HashSet<string> Down { get; } = [];
        public bool Listed { get; set; } = true;
        public string[] Asked { get { lock (_asked) return [.. _asked.Order(StringComparer.Ordinal)]; } }
        public void Forget() { lock (_asked) _asked.Clear(); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath["/api/v2/".Length..];
            if (route == "tickers/renames") return Json("{\"results\":[]}");
            if (route == "tickers")
                return !Listed ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)) : Json(JsonSerializer.Serialize(new
                {
                    results = new[] { ("PETR4", "stock"), ("TEST3", "stock"), ("UNIT11", "unit"), ("FUND11", "fii"), ("TEST34", "bdr"), ("ETFX11", "etf") }
                        .Select(t => new { symbol = t.Item1, name = "Listed " + t.Item1, subType = t.Item2 }),
                    pagination = new { page = 1, limit = 2000, totalItems = 6, totalPages = 1, hasNextPage = false }
                }));
            var query = request.RequestUri.PathAndQuery["/api/v2/".Length..];
            lock (_asked) _asked.Add(query);
            if (Down.Contains(route)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            var page = query.Split("&page=") is [_, var rest] ? int.Parse(rest.Split('&')[0], System.Globalization.CultureInfo.InvariantCulture) : 1;
            return Answers.TryGetValue(route, out var answer) ? Json(answer(page)) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    /// Each call is a new process: only the repository is shared.
    private BrapiOwnershipReader Instance()
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1000 });
        _caches.Add(cache);
        var client = new BrapiClient(new StubHttpClientFactory(_net), new(cache, _repo), () => "test-key");
        return new(client, new(client, _repo, clock: _clock), cache, _repo, clock: _clock);
    }

    private static OwnershipReading Read(SourceReading<OwnershipReading> reading)
    {
        Assert.Null(reading.Reason);
        return reading.Value!;
    }

    private static object Trade(string id, string day, string group, string movement, string? quantity, string? volume, string type = "Ações",
        string? relation = "company") => new
        {
            id,
            reportDate = day[..8] + "01",
            transactionDate = day,
            companyRelation = relation,
            roleGroup = group,
            direction = movement.StartsWith("Venda", StringComparison.Ordinal) || movement.StartsWith("Desl", StringComparison.Ordinal) ? "debit" : "credit",
            movementType = movement,
            securityType = type,
            securityClass = "ON",
            quantity,
            volume
        };

    private void Answer(string route, object data) => Answer(route, _ => data);

    private void Answer(string route, Func<int, object> data) => _net.Answers[route] = page =>
        JsonSerializer.Serialize(new { results = new[] { new { requestedSymbol = "TEST3", symbol = "TEST3", changed = false, data = data(page) } } });

    private void AnswerTrades(params object[] rows) => Answer(Trades, new
    {
        companyName = "Synthetic",
        latestReportDate = "2026-11-01",
        transactions = rows,
        pagination = new { page = 1, limit = 100, total = rows.Length, hasMore = false }
    });

    private void AnswerHolders(params object[] rows) =>
        Answer(Holders, new { companyName = "Synthetic", filing = new { referenceDate = "2026-12-31" }, shareholders = rows, freeFloat = new { totalPercent = 40.5 } });

    private void Petrobras()
    {
        _net.Answers[Trades] = _ => Recorded("stocks-insider-transactions.PETR4");
        _net.Answers[Holders] = _ => Recorded("stocks-shareholders.PETR4");
    }

    [Fact]
    public async Task TheRecordedCompanyHasItsOwnersAndOnlyWhatWasBoughtAndSold()
    {
        Petrobras();
        var reading = Read(await Instance().ReadAsync("PETR4", default));

        Assert.Equal(("PETR4", "PETROLEO BRASILEIRO S.A. PETROBRAS", "brapi", "2026-12-30T15:00:00.0000000Z"),
            (reading.Ticker, reading.CompanyName, reading.Source, reading.FetchedAt));
        Assert.Empty(reading.Reasons);
        Assert.Equal("2026-11-01", reading.Insiders!.LatestReportDate);
        // One purchase of the directors. Taking office and leaving are neither a purchase nor a sale.
        Assert.Equal(new InsiderMonth("2026-11", "director", "credit", 500, 23407.02), reading.Insiders.Months.Single(m => m is { Month: "2026-11", RoleGroup: "director" }));
        Assert.DoesNotContain(reading.Insiders.Months, m => m.RoleGroup == "statutoryBody");
        Assert.Equal(reading.Insiders.Months.OrderBy(m => m.Month, StringComparer.Ordinal).Select(m => m.Month), reading.Insiders.Months.Select(m => m.Month));

        var owners = reading.Shareholders!;
        Assert.True(owners is { ReferenceDate: "2026-12-31", FreeFloatPct: 61.212, Holders.Count: 5, HolderCounts: { Individuals: 1175160, Companies: 5987, Institutions: 2628 } });
        Assert.True(owners.Holders[0] is { Kind: "government", IsController: true, TotalPct: 29.021, CommonPct: 50.26, PreferredPct: 0 });
        // 24 months, the current one included.
        Assert.Equal(["stocks/insider-transactions?symbols=PETR4&startDate=2025-01-01&endDate=2026-12-30&page=1&limit=100",
            "stocks/shareholders?symbols=PETR4"], _net.Asked);
    }

    [Fact]
    public async Task TheRecordedTwoYearsComeInTwoPagesAndEveryMonthIsSummed()
    {
        _net.Answers[Trades] = page => Recorded("stocks-insider-transactions.PETR4.24-meses" + (page == 2 ? ".2" : ""));
        var reading = Read(await Instance().ReadAsync("PETR4", default));
        Assert.Equal(2, _net.Asked.Count(a => a.StartsWith(Trades, StringComparison.Ordinal)));
        Assert.DoesNotContain("insiders_partial", reading.Reasons);
        var months = reading.Insiders!.Months;
        Assert.Equal(("2025-01", "2026-11", 26), (months[0].Month, months[^1].Month, months.Count));
        Assert.Equal(new InsiderMonth("2025-01", "board", "credit", 41, 1513.31), months[0]);
        Assert.True(months.Single(m => m.Month == "2026-05") is { RoleGroup: "controller", Direction: "debit", Quantity: 102387151, VolumeBrl: > 4_601_094_202 and < 4_601_094_203 });
        Assert.Equal(new InsiderMonth("2026-03", "board", "debit", 20000, 896807.76), months.Single(m => m is { Month: "2026-03", RoleGroup: "board" }));
        // No administrator traded in these.
        Assert.DoesNotContain(months, m => m.Month is "2025-05" or "2025-06" or "2025-10" or "2025-12" or "2026-08" or "2026-10");
    }

    [Fact]
    public async Task TheRecordedPurchaseWithoutAPriceHasNoVolumeInsteadOfZero()
    {
        _net.Answers[Trades] = page => Recorded("stocks-insider-transactions.PETR4.24-meses" + (page == 2 ? ".2" : ""));
        var months = Read(await Instance().ReadAsync("PETR4", default)).Insiders!.Months;
        // The source writes 0.0000000000 as the price and the volume it was not told.
        Assert.Equal([("2025-04", 1150d, null), ("2025-11", 2, null), ("2026-02", 135, null)],
            months.Where(m => m.VolumeBrl is null).Select(m => (m.Month, m.Quantity!.Value, m.VolumeBrl)));
        Assert.DoesNotContain(months, m => m.VolumeBrl == 0);
    }

    [Fact]
    public async Task TheRecordedOwnersOfACompanyWithOnlyCommonShares()
    {
        _net.Answers[Holders] = _ => Recorded("stocks-shareholders.MGLU3");
        var reading = Read(await Instance().ReadAsync("MGLU3", default));
        Assert.Equal("MAGAZINE LUIZA S.A.", reading.CompanyName);
        var owners = reading.Shareholders!;
        Assert.True(owners is { ReferenceDate: "2026-12-31", FreeFloatPct: 50.419, Holders.Count: 9, HolderCounts: { Individuals: 318038, Companies: 1556, Institutions: 232 } });
        Assert.True(owners.Holders[0] is { Kind: "company", IsController: true, TotalPct: 45.043, CommonPct: 45.043, PreferredPct: 0 });
        Assert.True(owners.Holders[1] is { Kind: "company", IsController: false, TotalPct: 5.034 });
        Assert.Equal(owners.Holders.Select(h => h.TotalPct).OrderDescending(), owners.Holders.Select(h => h.TotalPct));
    }

    [Fact]
    public async Task TheTradesAreSummedByMonthGroupAndDirection()
    {
        AnswerTrades(Trade("1", "2026-11-20", "board", "Compra à vista", "100", "1000.50"), Trade("2", "2026-11-03", "board", "Compra à vista", "50", "499.50"),
            Trade("3", "2026-11-04", "board", "Venda à vista", "10", "90"), Trade("4", "2026-11-04", "director", "Compra a termo", "7", "70"),
            Trade("5", "2026-10-04", "board", "Compra à vista", "1", "9"),
            // Not a trade, not a share, not this company, and the same row again.
            Trade("6", "2026-11-04", "board", "Posse", "999", "999"), Trade("7", "2026-11-04", "board", "Compra à vista", "999", "999", "Debêntures"),
            Trade("8", "2026-11-04", "board", "Compra à vista", "999", "999", relation: "subsidiary"), Trade("1", "2026-11-20", "board", "Compra à vista", "100", "1000.50"));
        var insiders = Read(await Instance().ReadAsync("TEST3", default)).Insiders!;
        Assert.Equal([new("2026-10", "board", "credit", 1, 9), new("2026-11", "board", "credit", 150, 1500), new("2026-11", "board", "debit", 10, 90),
            new("2026-11", "director", "credit", 7, 70)], insiders.Months);
    }

    [Theory]
    [InlineData("n/d")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1,5")]
    public async Task ANumberThatCannotBeReadLeavesTheSumAbsentNotZeroNorShort(string? volume)
    {
        AnswerTrades(Trade("1", "2026-11-20", "board", "Compra à vista", "100", volume), Trade("2", "2026-11-21", "board", "Compra à vista", "100", "500"));
        Assert.Equal(new InsiderMonth("2026-11", "board", "credit", 200, null), Assert.Single(Read(await Instance().ReadAsync("TEST3", default)).Insiders!.Months));
    }

    [Fact]
    public async Task RowsWithoutTheirFieldsDoNotBringTheReadingDown()
    {
        Answer(Trades, new { transactions = new object?[] { null, new { id = "1" }, new { movementType = "Compra à vista", securityType = "Ações", reportDate = "2026-11-01" } } });
        Answer(Holders, new { shareholders = new object?[] { null, new { kind = "company" }, new { name = "Bare" } } });
        var reading = Read(await Instance().ReadAsync("TEST3", default));
        Assert.Equal("Listed TEST3", reading.CompanyName);
        Assert.Null(reading.Insiders!.LatestReportDate);
        Assert.Equal(new InsiderMonth("2026-11", "unknown", "credit", null, null), Assert.Single(reading.Insiders.Months));
        Assert.True(reading.Shareholders is { ReferenceDate: null, FreeFloatPct: null, HolderCounts: null });
        Assert.Equal(new OwnershipHolder("Bare", null, null, null, null, null), Assert.Single(reading.Shareholders!.Holders));
    }

    [Fact]
    public async Task OnlyTheFifteenLargestHoldersAreShown()
    {
        AnswerHolders([new { name = "Unknown part" }, .. Enumerable.Range(1, 20).Select(i => (object)new { name = $"Holder {i}", totalPercent = (double)i })]);
        var holders = Read(await Instance().ReadAsync("TEST3", default)).Shareholders!.Holders;
        Assert.Equal(Enumerable.Range(6, 15).Reverse().Select(i => $"Holder {i}"), holders.Select(h => h.Name));
    }

    private static object Page(int page, int total, string day) => new
    {
        latestReportDate = "2026-11-01",
        transactions = new[] { Trade($"{page}", day, "board", "Compra à vista", "1", "10") },
        pagination = new { page, limit = 100, total, hasMore = page * 100 < total }
    };

    [Fact]
    public async Task EveryPageIsReadAndAPageThatFailsIsNotHalfOfTheTrades()
    {
        Answer(Trades, page => Page(page, 250, "2026-11-05"));
        Assert.Equal(3, Assert.Single(Read(await Instance().ReadAsync("TEST3", default)).Insiders!.Months).Quantity);
        Assert.Equal(3, _net.Asked.Count(a => a.StartsWith(Trades, StringComparison.Ordinal)));

        AnswerHolders(new { name = "Synthetic", totalPercent = 10 });
        Answer(Trades, page => page == 3 ? throw new HttpRequestException("synthetic") : Page(page, 250, "2026-11-05"));
        var other = Read(await Instance().ReadAsync("UNIT11", default));
        Assert.Null(other.Insiders);
        Assert.Equal([ReadingReasons.NotAvailable], other.Reasons);
        Assert.NotNull(other.Shareholders);
    }

    [Fact]
    public async Task BeyondTheLastPageReadTheMonthThatMayBeCutIsLeftOut()
    {
        // One month for each page, newest first.
        Answer(Trades, page => Page(page, 5000, new DateOnly(2026, 12, 5).AddMonths(-page).ToString("yyyy-MM-dd")));
        var reading = Read(await Instance().ReadAsync("TEST3", default));
        Assert.Equal(10, _net.Asked.Count(a => a.StartsWith(Trades, StringComparison.Ordinal)));
        Assert.Equal(("2026-03", 9), (reading.Insiders!.Months[0].Month, reading.Insiders.Months.Count));
        Assert.Contains("insiders_partial", reading.Reasons);
    }

    [Theory]
    [InlineData("FUND11")]
    [InlineData("ETFX11")]
    [InlineData("TEST34")]
    public async Task AnotherClassHasNoOwnersAndSpendsNothing(string ticker)
    {
        Assert.Equal(ReadingReasons.NotApplicable, (await Instance().ReadAsync(ticker, default)).Reason);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task WithoutTheCatalogOnlyACodeOfAShareIsAsked()
    {
        _net.Listed = false;
        Petrobras();
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance().ReadAsync("UNIT11", default)).Reason);
        Assert.Empty(_net.Asked);
        Assert.NotNull((await Instance().ReadAsync("PETR4", default)).Value);
    }

    [Fact]
    public async Task TheReadingLastsAWeekForEveryInstanceAndTheOldOneServesWhenTheSourceStops()
    {
        Petrobras();
        await Instance().ReadAsync("PETR4", default);
        _net.Forget();
        _clock.Now += TimeSpan.FromDays(6);
        Assert.Equal("2026-12-30T15:00:00.0000000Z", Read(await Instance().ReadAsync("PETR4", default)).FetchedAt);
        Assert.Empty(_net.Asked);

        _clock.Now += TimeSpan.FromDays(2);
        _net.Down.UnionWith([Trades, Holders]);
        var reader = Instance();
        var old = Read(await reader.ReadAsync("PETR4", default));
        Assert.Equal("2026-12-30T15:00:00.0000000Z", old.FetchedAt);
        Assert.NotNull(old.Insiders);
        // The source is not asked again at each reading.
        var asked = _net.Asked.Length;
        await reader.ReadAsync("PETR4", default);
        Assert.Equal(asked, _net.Asked.Length);

        _net.Down.Clear();
        _clock.Now += TimeSpan.FromMinutes(6);
        Assert.Equal("2027-01-07T15:06:00.0000000Z", Read(await reader.ReadAsync("PETR4", default)).FetchedAt);
    }

    [Theory]
    [InlineData("""{"results":"other"}""")]
    [InlineData("""{"results":[{"requestedSymbol":"TEST3","symbol":"TEST3","changed":false,"data":{"transactions":7,"shareholders":7}}]}""")]
    [InlineData("""{"results":[{"requestedSymbol":"TEST3","symbol":"TEST3","changed":false,"data":null}]}""")]
    [InlineData("not json")]
    public async Task AnUnexpectedAnswerIsAReasonAndNotAnError(string body)
    {
        _net.Answers[Trades] = _net.Answers[Holders] = _ => body;
        Assert.Equal(ReadingReasons.NotAvailable, (await Instance().ReadAsync("TEST3", default)).Reason);
    }

    [Fact]
    public async Task ManyReadersAtOnceAskOnce()
    {
        Petrobras();
        var reader = Instance();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => reader.ReadAsync("PETR4", default)));
        Assert.Equal(2, _net.Asked.Length);
    }
}
