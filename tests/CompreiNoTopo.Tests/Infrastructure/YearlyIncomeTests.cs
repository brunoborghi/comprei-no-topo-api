using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The feed publishes one total for each distribution, and brapi and B3 publish its installments. Over the recorded answers of
// both about the same share, the income of a year is what brapi says was paid, and not that plus the totals.
public sealed class YearlyIncomeTests : IDisposable
{
    private readonly List<MemoryCache> _caches = [];
    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", name + ".json"));

    private sealed class Net(string feed, string brapi) : HttpMessageHandler
    {
        private const string Catalog = "{\"results\":[{\"symbol\":\"ITUB4\",\"name\":\"ITUB4\",\"subType\":\"stock\",\"isActive\":true}]," +
            "\"pagination\":{\"page\":1,\"limit\":2000,\"totalItems\":1,\"totalPages\":1,\"hasNextPage\":false}}";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var body = uri.Host.Contains("yahoo", StringComparison.Ordinal) ? feed
                : uri.Host != "brapi.dev" ? null
                : uri.AbsolutePath switch { "/api/v2/stocks/dividends" => brapi, "/api/v2/tickers" => Catalog, _ => null };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private async Task<DynamicAssetProfilePayload> ProfileAsync(string feed, string brapi, InMemorySharedMarketRepository? repo = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        var market = new MarketProxyService(new StubHttpClientFactory(new Net(feed, brapi)), cache, repo ?? new InMemorySharedMarketRepository(),
            brapiToken: () => "test-key", brapiDailyBudget: () => "100", brapiQuoteBudget: () => "50");
        return (await market.GetDynamicAssetProfileAsync("ITUB4", default))!;
    }

    private static double Income(IEnumerable<ServerCorporateEvent> events, int year) => events
        .Where(e => e.Kind is "dividend" or "jcp" && e.ExDate.StartsWith(year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        .Sum(e => e.AmountPerShare!.Value);

    [Fact]
    public async Task TheRecordedYearsAreWhatWasPaidAndNotTheTotalsOfTheFeedToo()
    {
        var brapi = Recorded("brapi/v2/stocks-dividends.ITUB4");
        var profile = await ProfileAsync(Recorded("yahoo/chart-events.ITUB4"), brapi);

        var paid = JsonDocument.Parse(brapi).RootElement.GetProperty("results")[0].GetProperty("data").GetProperty("cashDividends").EnumerateArray()
            .Select(c => (Year: int.Parse(c.GetProperty("lastDatePrior").GetString()![..4], CultureInfo.InvariantCulture), Raw: c.GetProperty("rawRate").GetDouble()))
            .ToLookup(c => c.Year, c => c.Raw);
        var year = DateTime.UtcNow.Year;
        Assert.Equal(5, profile.AnnualDps5y.Count);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(paid[year - 4 + i].Sum(), profile.AnnualDps5y[i], 1e-3);
            // The app only names the years when the events of the profile add up to the list.
            Assert.Equal(Income(profile.Events, year - 4 + i), profile.AnnualDps5y[i], 1e-4);
        }
    }

    [Fact]
    public async Task ThePortfolioReadsTheSameStoredHistoryWithoutTheTotals()
    {
        var repo = new InMemorySharedMarketRepository();
        await ProfileAsync(Recorded("yahoo/chart-events.ITUB4"), Recorded("brapi/v2/stocks-dividends.ITUB4"), repo);
        var stored = (await repo.GetCorporateEventsCacheDocumentAsync("ITUB4", default))!.Events;
        // Nothing left the document: the totals are still there, and each reader takes them out.
        Assert.Contains(stored, e => e.Source == "yahoo" && e.ExDate == "2025-02-18");

        static List<HistoricalDividendEvent> Read(IEnumerable<ServerCorporateEvent> events) => [.. events.Where(e => e.Kind is "dividend" or "jcp")
            .Select(e => new HistoricalDividendEvent(DateOnly.Parse(e.ExDate, CultureInfo.InvariantCulture), e.AmountPerShare!.Value, e.Currency, e.Kind == "jcp",
                e.PaymentDate is { } pay ? DateOnly.Parse(pay, CultureInfo.InvariantCulture) : null, e.Source, e.Label, e.Id, RecordDate: e.RecordDate))];
        var asOf = new DateOnly(2026, 12, 31);
        PortfolioTransaction[] ledger = [new("buy", "u", "2022-01-10", "Renda", "Compra", "ITUB4", "Ações BR", 100, 20, 2000, 0, "Confirmado", "")];
        (double Asset, double Book, int Rights) Total(List<HistoricalDividendEvent> events)
        {
            var book = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(ledger, [], asOf,
                new(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ITUB4"] = events }));
            return (PortfolioProfitabilityEngine.ComputeListedAssetProfitability(ledger, 3000, 2000, 1, false, asOf,
                corporateDividends: events, assetClass: "Ações BR", ticker: "ITUB4").TotalDividendsBrl, book.TotalAllTimeBrl, book.IncomeBook!.Rights.Count);
        }
        var paid = Total(Read(stored.Where(e => e.Source != "yahoo")));
        Assert.True(paid.Asset > 0 && paid.Book > 0);
        Assert.Equal(paid, Total(Read(stored)));

        // The monthly returns, the estimated months and the risk come from the same book: not one number changes.
        var closes = Enumerable.Range(0, 60).Select(i => new DateOnly(2022, 1, 1).AddMonths(i))
            .ToDictionary(m => m.ToString("yyyy-MM", CultureInfo.InvariantCulture), m => 20d + m.Month % 5);
        ReturnReport Returns(List<HistoricalDividendEvent> events)
        {
            var market = new ConsolidationMarketContext(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ITUB4"] = events },
                MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>> { ["ITUB4"] = closes },
                IncomeMonths: new Dictionary<string, IReadOnlySet<string>>());
            var held = new PortfolioAsset("a", "u", "ITUB4", "ITUB4", "Ações BR", "", "BRL", 100, 20, 22, 1, 2200, 2000);
            return ObservedReturns.Build(ledger, [held], asOf, market, PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(ledger, [held], asOf, market));
        }
        var returns = Returns(Read(stored.Where(e => e.Source != "yahoo")));
        Assert.Contains(returns.ManagementScope!.Instruments.Single().EstimatedMonths, m => m.ReturnPct != 0);
        Assert.Equal(JsonSerializer.Serialize(returns), JsonSerializer.Serialize(Returns(Read(stored))));
    }

    private static string Feed(params (DateTime Day, double Amount)[] totals) =>
        "{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\",\"regularMarketPrice\":10},\"events\":{\"dividends\":{" +
        string.Join(',', totals.Select(t => FormattableString.Invariant(
            $"\"{new DateTimeOffset(t.Day.AddHours(13), TimeSpan.Zero).ToUnixTimeSeconds()}\":{{\"amount\":{t.Amount},\"date\":{new DateTimeOffset(t.Day.AddHours(13), TimeSpan.Zero).ToUnixTimeSeconds()}}}"))) +
        "}}}]}}";

    private static string Brapi(params (DateTime Day, double Raw, DateTime Pay, string Label)[] rows) =>
        "{\"results\":[{\"requestedSymbol\":\"ITUB4\",\"symbol\":\"ITUB4\",\"changed\":false,\"data\":{\"stockDividends\":[],\"cashDividends\":[" +
        string.Join(',', rows.Select(r => FormattableString.Invariant(
            $"{{\"label\":\"{r.Label}\",\"rate\":{r.Raw},\"rawRate\":{r.Raw},\"lastDatePrior\":\"{r.Day:yyyy-MM-dd}T03:00:00.000Z\",\"paymentDate\":\"{r.Pay:yyyy-MM-dd}T03:00:00.000Z\"}}"))) +
        "]}}]}";

    [Fact]
    public async Task ATotalPaidInInstallmentsCountsOnceInTheYieldOfTwelveMonths()
    {
        var day = DateTime.UtcNow.Date.AddDays(-60);
        var profile = await ProfileAsync(Feed((day.AddDays(1), 1)),
            Brapi((day, 0.5, day.AddDays(30), "JCP"), (day, 0.3, day.AddDays(60), "JCP"), (day, 0.2, day.AddDays(60), "DIVIDENDO")));
        Assert.Equal(10, profile.Dy12m);
        Assert.Equal(10, profile.Fundamentals.DividendYieldPct);
        Assert.Equal(3, profile.Events.Count);
        Assert.All(profile.Events, e => Assert.Equal("brapi", e.Source));
    }

    [Fact]
    public async Task WhatNoOtherSourceSettledStays()
    {
        var day = DateTime.UtcNow.Date.AddDays(-60);
        // The first total misses one installment, and nobody else told about the second.
        var profile = await ProfileAsync(Feed((day.AddDays(1), 1), (day.AddDays(20), 0.7)), Brapi((day, 0.6, day.AddDays(30), "JCP")));
        Assert.Equal(17, profile.Dy12m);
        Assert.Equal([0.6, 0.4, 0.7], profile.Events.Select(e => e.AmountPerShare!.Value));
    }

    /// The corporate lines of the calendar: source, ex-date and payment.
    private async Task<(string Source, string ExDate, string? Payment)[]> CalendarAsync(string feed, string brapi, DateTime from, DateTime to)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        var http = new StubHttpClientFactory(new Net(feed, brapi));
        var market = new MarketProxyService(http, cache, new InMemorySharedMarketRepository(),
            brapiToken: () => "test-key", brapiDailyBudget: () => "100", brapiQuoteBudget: () => "50");
        var page = await new MarketCalendarService(market, new DadosDeMercadoService(http, cache), http, cache).GetCalendarAsync(
            from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "ITUB4", null, 1, 200, default);
        return [.. JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web).GetProperty("items").EnumerateArray()
            .Where(i => i.TryGetProperty("exDate", out var ex) && ex.ValueKind == JsonValueKind.String)
            .Select(i => (i.GetProperty("source").GetString()!, i.GetProperty("exDate").GetString()!,
                i.TryGetProperty("paymentDate", out var pay) ? pay.GetString() : null))];
    }

    [Fact]
    public async Task TheCalendarHasTheRecordedInstallmentsAndNotTheTotalsToo()
    {
        var (from, to) = (DateTime.UtcNow.Date.AddMonths(-11), DateTime.UtcNow.Date.AddMonths(12));
        // Both recorded answers end in the same month. Long after it there is nothing of theirs in the window of a year.
        var lines = await CalendarAsync(Recorded("yahoo/chart-events.ITUB4"), Recorded("brapi/v2/stocks-dividends.ITUB4"), from, to);
        Assert.DoesNotContain(lines, l => l.Source == "yahoo");
        if (DateTime.UtcNow < new DateTime(2027, 6, 1)) Assert.NotEmpty(lines);
    }

    [Fact]
    public async Task ATotalPaidInInstallmentsIsNotALineOfTheCalendar()
    {
        var day = DateTime.UtcNow.Date.AddDays(-20);
        static string Text(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var feed = Feed((day.AddDays(1), 1));
        var whole = await CalendarAsync(feed, Brapi((day, 0.6, day.AddDays(30), "JCP"), (day, 0.4, day.AddDays(60), "DIVIDENDO")), day.AddDays(-5), day.AddDays(90));
        Assert.Equal([("brapi", Text(day), Text(day.AddDays(30))), ("brapi", Text(day), Text(day.AddDays(60)))], whole);

        // What nobody else told about is still a line, without a payment date.
        var missing = await CalendarAsync(feed, Brapi((day, 0.6, day.AddDays(30), "JCP")), day.AddDays(-5), day.AddDays(90));
        Assert.Equal([("yahoo", Text(day.AddDays(1)), null), ("brapi", Text(day), Text(day.AddDays(30)))], missing);
    }

    [Fact]
    public async Task TheTotalOfTheFirstDayIsMatchedWithInstallmentsOfBeforeIt()
    {
        var first = DateTime.UtcNow.Date.AddYears(-5);
        var profile = await ProfileAsync(Feed((first, 1), (first.AddDays(90), 0.7)),
            Brapi((first.AddDays(-1), 0.6, first.AddDays(30), "JCP"), (first.AddDays(-1), 0.4, first.AddDays(60), "DIVIDENDO")));
        Assert.Equal(0.7, Assert.Single(profile.Events).AmountPerShare);
    }
}
