using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The results and the subscriptions of the calendar, through the route and with the services as the host registers them.
// The answers about PETR4, VALE3, ITUB4 and MGLU3, public test tickers, are the recorded ones; the rest is synthetic.
public sealed class BrapiCalendarTests
{
    private const string Results = "/api/v2/stocks/earnings-calendar", Dividends = "/api/v2/stocks/dividends";
    private static readonly int Year = DateTime.UtcNow.Year;
    private static readonly string Whole = $"&from={Year}-01-01&to={Year}-12-31&limit=100&feedVersion=2";

    private sealed class Upstream : HttpMessageHandler
    {
        private readonly List<string> _asked = [];
        public Dictionary<string, string> Answers { get; } = [];
        public HttpStatusCode Otherwise { get; set; } = HttpStatusCode.NotFound;
        public bool Hangs { get; set; }
        /// The rights of the calendar have a window. The income, which has its own reader, is asked for without one.
        public string[] AskedForRights() => [.. Asked(Dividends).Where(a => a.Contains("startDate=", StringComparison.Ordinal))];
        public string[] Asked(string text) { lock (_asked) return [.. _asked.Where(a => a.Contains(text, StringComparison.Ordinal))]; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (_asked) _asked.Add(uri.PathAndQuery);
            if (uri.AbsolutePath is Results or Dividends)
            {
                if (Hangs) await Task.Delay(Timeout.Infinite, ct);
                return Answers.TryGetValue(uri.AbsolutePath, out var own) ? Ok(own) : new(Otherwise);
            }
            // The feed the results had: one date for each company.
            if (uri.Query.Contains("modules=calendarEvents", StringComparison.Ordinal))
                return Ok("{\"quoteSummary\":{\"result\":[{\"calendarEvents\":{\"earnings\":{\"earningsDate\":[{\"fmt\":\"" + Year + "-08-20\"}]}}}]}}");
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private static WebApplicationFactory<Program> Host(Upstream upstream, string? key = "test-key") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => key));
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => upstream));
            });
        });

    private static async Task<JsonElement> Calendar(WebApplicationFactory<Program> host, string query)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        using var response = await client.GetAsync("/api/v1/market/calendar?" + query);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static JsonElement[] Items(JsonElement page, string category) =>
        [.. page.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("category").GetString() == category)];

    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static string[] Coverage(JsonElement page, string list) => [.. page.GetProperty("coverage").GetProperty(list).EnumerateArray().Select(s => s.GetString()!)];

    private static object Result(string ticker, string period, string? date, string? dateStatus, string? status, object[]? changes = null, string? call = null) => new
    {
        id = $"cvm:{ticker}:{period}",
        tickers = new[] { ticker },
        fiscalYear = Year,
        fiscalPeriod = period,
        date,
        dateStatus,
        status,
        callDate = call,
        dateChanges = changes
    };

    private static string Page(params object?[] rows) =>
        JsonSerializer.Serialize(new { results = rows, pagination = new { page = 1, limit = 100, total = rows.Length, hasMore = false } });

    private static string Rights(string ticker, params object?[] rows) => JsonSerializer.Serialize(new
    {
        results = new[]
        {
            new { requestedSymbol = ticker, symbol = ticker, changed = false, data = new
            {
                cashDividends = new[] { new { label = "DIVIDENDO", rate = 9.87, paymentDate = $"{Year}-06-10", lastDatePrior = $"{Year}-06-01" } },
                subscriptions = rows
            } }
        }
    });

    [Fact]
    public async Task TheRecordedCompanyShowsWhatWasPublishedAndWhatIsScheduled()
    {
        var upstream = new Upstream { Answers = { [Results] = Recorded("stocks-earnings-calendar.PETR4") } };
        using var host = Host(upstream);
        var results = Items(await Calendar(host, "tickers=PETR4&from=2026-10-01&to=2027-03-31&limit=100"), "Balanços");
        Assert.Equal(["2026-11-10", "2027-03-04"], results.Select(r => Text(r, "date")));
        Assert.Equal([("published", "Q32026", "confirmed"), ("scheduled", "FY2026", "confirmed")],
            results.Select(r => (Text(r, "status")!, Text(r, "fiscalPeriod")!, Text(r, "confirmation")!)));
        Assert.All(results, r => Assert.Equal(("PETR4", "brapi", "Balanço PETR4"), (Text(r, "ticker"), Text(r, "source"), Text(r, "title"))));
        // Whole years, so that every window inside them shares the answer. Yahoo is not asked for what the provider has.
        Assert.Contains("symbols=PETR4&from=2026-01-01&to=2027-12-31", Assert.Single(upstream.Asked("earnings-calendar")), StringComparison.Ordinal);
        Assert.Empty(upstream.Asked("calendarEvents"));
        await Calendar(host, "tickers=PETR4&from=2026-05-01&to=2027-01-31");
        Assert.Single(upstream.Asked("earnings-calendar"));
    }

    [Fact]
    public async Task TheRecordedBatchHasEveryCompanyAndTheResultsThatWereMoved()
    {
        var upstream = new Upstream { Answers = { [Results] = Recorded("stocks-earnings-calendar.lote") } };
        using var host = Host(upstream);
        var results = Items(await Calendar(host, "tickers=PETR4,VALE3,ITUB4,MGLU3&from=2026-01-01&to=2027-12-31&limit=100"), "Balanços");
        // Eight periods of each. The other class of the company, in the same row, was not asked for.
        Assert.Equal([("ITUB4", 8), ("MGLU3", 8), ("PETR4", 8), ("VALE3", 8)], results.GroupBy(r => Text(r, "ticker")!).Select(g => (g.Key, g.Count())).Order());
        Assert.All(results, r => Assert.Equal("confirmed", Text(r, "confirmation")));
        Assert.Equal((16, 16), (results.Count(r => Text(r, "status") == "published"), results.Count(r => Text(r, "status") == "scheduled")));
        // The day of the call moved too, and is not the day of the result.
        Assert.Equal([("2026-03-12", "Balanço MGLU3 (antes: 05/03)", "FY2025", "2026-03-13"), ("2026-11-09", "Balanço MGLU3 (antes: 05/11)", "Q32026", "2026-11-10")],
            results.Where(r => Text(r, "title")!.Contains("antes", StringComparison.Ordinal))
                .Select(r => (Text(r, "date")!, Text(r, "title")!, Text(r, "fiscalPeriod")!, Text(r, "callDate")!)));
        Assert.Empty(upstream.Asked("calendarEvents"));
    }

    [Fact]
    public async Task TheRecordedSubscriptionHasItsPeriodAndItsPriceAndTheStartCutsIt()
    {
        const string Asked = "tickers=MGLU3&from=2024-01-01&to=2024-12-31&limit=100";
        using var host = Host(new Upstream { Answers = { [Dividends] = Recorded("stocks-dividends.MGLU3.subscricoes") } });
        var item = Assert.Single(Items(await Calendar(host, Asked), "Subscrições"));
        Assert.Equal(("2024-02-01", "2024-02-01", "2024-02-27", "2024-01-31", "unknown"),
            (Text(item, "date"), Text(item, "tradingStart"), Text(item, "tradingEnd"), Text(item, "recordDate"), Text(item, "confirmation")));
        Assert.Equal((1.95, "Subscrição MGLU3"), (item.GetProperty("priceUnit").GetDouble(), Text(item, "title")));

        using var later = Host(new Upstream { Answers = { [Dividends] = Recorded("stocks-dividends.MGLU3.depois") } });
        Assert.Empty(Items(await Calendar(later, Asked), "Subscrições"));
    }

    [Theory]
    [InlineData("confirmed", "confirmed")]
    [InlineData("estimated", "estimated")]
    [InlineData("tentative", "estimated")]
    [InlineData(null, "estimated")]
    public async Task ADateIsConfirmedOnlyWhenTheSourceSaysSo(string? said, string shown)
    {
        using var host = Host(new Upstream { Answers = { [Results] = Page(Result("TEST3", "Q2", $"{Year}-08-10", said, "other", call: $"{Year}-08-11")) } });
        var item = Assert.Single(Items(await Calendar(host, "tickers=TEST3" + Whole), "Balanços"));
        Assert.Equal((shown, null, $"{Year}-08-11"), (Text(item, "confirmation"), Text(item, "status"), Text(item, "callDate")));
    }

    [Fact]
    public async Task ARescheduledResultHasTheNewDateAndTellsTheOldOne()
    {
        static object Change(string field, string from, string to, string at) => new { field, from, to, announcedAt = at };
        using var host = Host(new Upstream
        {
            Answers =
            {
                [Results] = Page(
                    Result("TEST3", "Q1", $"{Year}-05-20", "confirmed", "scheduled", [Change("date", $"{Year}-05-02", $"{Year}-05-10", $"{Year}-03-01"),
                        Change("date", $"{Year}-05-10", $"{Year}-05-20", $"{Year}-04-01"), Change("callDate", $"{Year}-05-11", $"{Year}-05-20", $"{Year}-04-02")]),
                    Result("TEST3", "Q2", $"{Year}-08-10", "confirmed", "scheduled", ["unexpected", new { field = 3 }, Change("date", "soon", $"{Year}-08-10", "")]),
                    Result("TEST3", "FY", $"{Year}-02-10", "confirmed", "overdue", [Change("date", $"{Year - 1}-12-30", $"{Year}-02-10", "")]))
            }
        });
        Assert.Equal([$"Balanço TEST3 (antes: 30/12/{Year - 1})", "Balanço TEST3 (antes: 10/05)", "Balanço TEST3"],
            Items(await Calendar(host, "tickers=TEST3" + Whole), "Balanços").Select(i => Text(i, "title")));
    }

    [Fact]
    public async Task YahooAnswersOnlyForTheCompanyTheProviderDidNotBring()
    {
        // A row without a date brings nothing to a calendar.
        var upstream = new Upstream { Answers = { [Results] = Page(Result("TEST3", "Q2", $"{Year}-08-10", "confirmed", "scheduled"), Result("OTHR3", "Q2", null, null, null), null, new { id = "x" }) } };
        using var host = Host(upstream);
        var page = await Calendar(host, "tickers=TEST3,OTHR3" + Whole);
        Assert.Equal([("TEST3", "brapi", "confirmed"), ("OTHR3", "yahoo", "estimated")],
            Items(page, "Balanços").Select(i => (Text(i, "ticker")!, Text(i, "source")!, Text(i, "confirmation")!)));
        Assert.DoesNotContain("brapi:earnings", Coverage(page, "unavailable"));
        Assert.All(upstream.Asked("calendarEvents"), a => Assert.Contains("OTHR3", a, StringComparison.Ordinal));
        Assert.Single(upstream.Asked("earnings-calendar"));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unexpected")]
    [InlineData("hangs")]
    [InlineData("without a key")]
    public async Task WithoutTheProviderTheRestOfTheCalendarStaysAndTheCoverageSaysWhatIsMissing(string how)
    {
        var upstream = new Upstream { Otherwise = HttpStatusCode.BadRequest, Hangs = how == "hangs" };
        if (how == "unexpected") upstream.Answers[Results] = upstream.Answers[Dividends] = """{"results":{"a":1}}""";
        using var host = Host(upstream, how == "without a key" ? null : "test-key");
        var page = await Calendar(host, "tickers=TEST3" + Whole).WaitAsync(TimeSpan.FromSeconds(30));
        var item = Assert.Single(Items(page, "Balanços"));
        Assert.Equal(("yahoo", "estimated", null), (Text(item, "source"), Text(item, "confirmation"), Text(item, "status")));
        Assert.Empty(Items(page, "Subscrições"));
        Assert.Contains("brapi:earnings", Coverage(page, "unavailable"));
        Assert.Contains("brapi:subscriptions", Coverage(page, "unavailable"));
        // Nor is it asked again at each reading.
        var asked = upstream.Asked("/stocks/").Length;
        await Calendar(host, "tickers=TEST3" + Whole);
        Assert.Equal(asked, upstream.Asked("/stocks/").Length);
    }

    [Fact]
    public async Task ASubscriptionHasItsPeriodAndPriceAndIsNotIncome()
    {
        var upstream = new Upstream
        {
            Answers =
            {
                [Dividends] = Rights("TEST3", new { label = "SUBSCRICAO", percentage = 10.5, priceUnit = 12.5, lastDatePrior = $"{Year}-03-02", tradingPeriodStart = $"{Year}-03-04T03:00:00.000Z",
                    tradingPeriodEnd = $"{Year}-03-20", subscriptionDate = $"{Year}-03-25" }, new { label = "PRIORIDADE SUBS", subscriptionDate = $"{Year}-04-25" }, new { label = "SUBSCRICAO" }, null)
            }
        };
        using var host = Host(upstream);
        var page = await Calendar(host, "tickers=TEST3" + Whole);
        var rights = Items(page, "Subscrições");
        Assert.Equal(2, rights.Length);
        Assert.Equal(($"{Year}-03-04", $"{Year}-03-04", $"{Year}-03-20", $"{Year}-03-02", "Subscrição TEST3", "brapi"),
            (Text(rights[0], "date"), Text(rights[0], "tradingStart"), Text(rights[0], "tradingEnd"), Text(rights[0], "recordDate"), Text(rights[0], "title"), Text(rights[0], "source")));
        Assert.Equal(12.5, rights[0].GetProperty("priceUnit").GetDouble());
        // What the source left out is absent, and nothing here is a payment.
        Assert.Equal($"{Year}-04-25", Text(rights[1], "date"));
        Assert.False(rights[1].TryGetProperty("priceUnit", out _));
        Assert.False(rights[1].TryGetProperty("tradingStart", out _));
        Assert.All(rights, r => Assert.True(Text(r, "paymentDate") is null && Text(r, "exDate") is null));
        // The income in the same answer is not read from here.
        Assert.DoesNotContain(page.GetProperty("items").EnumerateArray(), i => Text(i, "date") == $"{Year}-06-10");
        Assert.Equal(rights.Select(r => Text(r, "id")), Items(await Calendar(host, $"tickers=TEST3{Whole}&category=Subscrições"), "Subscrições").Select(r => Text(r, "id")));
        Assert.Single(upstream.AskedForRights());
    }

    [Fact]
    public async Task OnlyCompaniesAreAskedInBatchesAndNobodyWithoutTickers()
    {
        var upstream = new Upstream();
        using var host = Host(upstream);
        await Calendar(host, "tickers=FUND11,TEST34,AAPL,BTC" + Whole);
        await Calendar(host, Whole[1..]);
        Assert.Empty(upstream.Asked("/stocks/earnings"));
        Assert.Empty(upstream.AskedForRights());
        await Calendar(host, "tickers=" + string.Join(',', Enumerable.Range(0, 21).Select(i => $"T{i:000}3")) + Whole);
        Assert.Equal((2, 2), (upstream.Asked("/stocks/earnings").Length, upstream.AskedForRights().Length));
    }

    [Fact]
    public async Task AWindowFarFromTodayAsksTheProviderNothing()
    {
        var upstream = new Upstream();
        using var host = Host(upstream);
        await Calendar(host, "tickers=TEST3&from=1990-01-01&to=1990-12-31");
        Assert.Empty(upstream.Asked("/stocks/earnings"));
        await Calendar(host, "tickers=TEST3&from=1990-01-01&to=2100-12-31");
        Assert.Contains($"from={Year - 5}-01-01&to={Year + 2}-12-31", Assert.Single(upstream.Asked("/stocks/earnings")), StringComparison.Ordinal);
    }
}
