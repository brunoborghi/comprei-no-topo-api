using System.Globalization;
using System.Net;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The closes of each day of the shares, stored once and read before any source.
public sealed class BrapiDailyClosesTests : IDisposable
{
    // A Wednesday, before the opening: the last session is Tuesday the 15th.
    private static readonly DateOnly Today = new(2026, 12, 16), Last = new(2026, 12, 15);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly InMemorySharedMarketRepository _store = new();
    private readonly Net _net = new();

    public void Dispose()
    {
        _cache.Dispose();
        _net.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
    }

    private sealed class Net : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Asked { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public HashSet<string> Absent { get; } = [];
        /// The bars of a ticker, by day: adjusted and traded.
        public Func<string, IEnumerable<(DateOnly Day, double? Adjusted, double? Raw)>> Bars { get; set; } = _ => [];
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            lock (Asked) Asked.Add(query);
            static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "null";
            var symbols = query.Split("symbols=")[1].Split('&')[0].Split(',');
            var rows = symbols.Where(s => !Absent.Contains(s)).Select(s => $"{{\"requestedSymbol\":\"{s}\",\"symbol\":\"{s}\",\"changed\":false,\"data\":{{\"usedInterval\":\"1d\",\"historicalDataPrice\":[" +
                string.Join(',', Bars(s).Select(b => $"{{\"date\":{TradingSessions.At(b.Day).ToUnixTimeSeconds()},\"close\":1,\"adjustedClose\":{Number(b.Adjusted)},\"rawClose\":{Number(b.Raw)}}}")) + "]}}");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{\"results\":[" + string.Join(',', rows) + "]}", Encoding.UTF8, "application/json") });
        }
    }

    private MarketProxyService Market(string? primary = null, string? key = "test-key") => new(_net, _cache, _store, brapiToken: () => key,
        sources: new MarketSourcePolicy(() => primary), clock: new Clock());

    private static DailyCloses Stored(string ticker, params (DateOnly Day, double Raw, double Adjusted)[] days) =>
        new(ticker, "BRL", "brapi", days.ToDictionary(d => d.Day, d => d.Raw)) { Adjusted = days.ToDictionary(d => d.Day, d => d.Adjusted) };

    [Fact]
    public async Task TheFirstLoadBringsTenYearsOfTheTradedAndTheAdjustedClose()
    {
        _net.Bars = _ => [(new(2026, 11, 30), 9, 20), (new(2026, 12, 1), 10, null), (Last, 11, 11.5), (Today, 12, 12)];
        var step = await Market().CollectDailyClosesAsync(["PETR4", "AAPL", "PETR4.SA"], default);

        Assert.Equal((1, 1, 0), (step!.Tickers, step.Updated, step.Gaps));
        Assert.Contains("range=10y&interval=1d&includeRaw=true", Assert.Single(_net.Asked));
        var kept = _store.Daily["PETR4"];
        Assert.Equal(("BRL", "brapi"), (kept.Currency, kept.Source));
        // A day without the traded close has no price, and today is not over.
        Assert.Equal([(new DateOnly(2026, 11, 30), 20d), (Last, 11.5)], kept.Closes.OrderBy(c => c.Key).Select(c => (c.Key, c.Value)));
        Assert.Equal(9, kept.Adjusted![new(2026, 11, 30)]);
        // Only the month that is over.
        Assert.Equal(new Dictionary<string, double> { ["2026-11"] = 20 }, _store.BrapiMonthly["PETR4"]);
    }

    [Fact]
    public async Task TwentyTickersAreFourRequestsAtFirstAndOneEachDay()
    {
        string[] tickers = [.. Enumerable.Range(0, 20).Select(i => $"TS{(char)('A' + i)}T3")];
        _net.Bars = _ => [(new(2026, 12, 14), 10, 10)];
        await Market().CollectDailyClosesAsync(tickers, default);
        Assert.Equal((4, 20), (_net.Asked.Count, _store.Daily.Count));

        _net.Asked.Clear();
        _net.Bars = _ => [(new(2026, 12, 14), 10, 10), (Last, 11, 11)];
        Assert.Equal((20, 20, 0), await Market().CollectDailyClosesAsync(tickers, default) is { } step ? (step.Tickers, step.Updated, step.Gaps) : default);
        Assert.Contains("startDate=2026-12-04", Assert.Single(_net.Asked));

        // The other runs of the same day ask for nothing.
        _net.Asked.Clear();
        await Market().CollectDailyClosesAsync(tickers, default);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task APaymentThatChangesTheAdjustedPastReadsTheSeriesAgainAndTheTradedPastStays()
    {
        _store.Daily["PETR4"] = Stored("PETR4", (new(2016, 1, 4), 5, 2), (new(2026, 12, 14), 10, 10));
        _net.Bars = _ => [(new(2026, 12, 14), 9.5, 10), (Last, 9.6, 9.6)];
        await Market().CollectDailyClosesAsync(["PETR4"], default);

        Assert.Equal(2, _net.Asked.Count);
        Assert.Contains("range=10y", _net.Asked[1]);
        var kept = _store.Daily["PETR4"];
        Assert.Equal((5, 10, 9.6), (kept.Closes[new(2016, 1, 4)], kept.Closes[new(2026, 12, 14)], kept.Closes[Last]));
        // An adjusted close of the older scale is not mixed with the new one.
        Assert.Equal([new(2026, 12, 14), Last], kept.Adjusted!.Keys.Order());
        Assert.Equal(9.5, kept.Adjusted[new(2026, 12, 14)]);
    }

    [Fact]
    public async Task WhatDidNotAnswerIsAGapAndKeepsWhatWasStored()
    {
        _store.Daily["VALE3"] = Stored("VALE3", (new(2026, 12, 14), 10, 10));
        _net.Status = HttpStatusCode.BadGateway;
        var step = await Market().CollectDailyClosesAsync(["PETR4", "VALE3"], default);
        Assert.Equal((2, 0, 2, "brapi_daily_closes_unavailable"), (step!.Tickers, step.Updated, step.Gaps, Assert.Single(step.Issues)));
        Assert.Equal(10, Assert.Single(_store.Daily["VALE3"].Closes).Value);
        Assert.False(_store.Daily.ContainsKey("PETR4"));

        _net.Status = HttpStatusCode.OK;
        _net.Absent.Add("PETR4");
        _net.Bars = _ => [(new(2026, 12, 14), 10, 10), (Last, 11, 11)];
        Assert.Equal((1, 1), await Market().CollectDailyClosesAsync(["PETR4", "VALE3"], default) is { } next ? (next.Updated, next.Gaps) : default);
    }

    [Fact]
    public async Task ReadingAsksNoSourceAndTheStoreOnlyOnce()
    {
        _store.Daily["PETR4"] = Stored("PETR4", (Last, 11.5, 11));
        var market = Market();
        Assert.Equal(11.5, (await market.GetTradedClosesAsync(["PETR4", "VALE3"], default))!.Raw["PETR4"][Last]);
        var again = await market.GetTradedClosesAsync(["PETR4", "VALE3"], default);
        Assert.Equal(["PETR4"], again!.Raw.Keys);
        Assert.Single(_store.DailyReads);
        Assert.Empty(_net.Asked);
    }

    [Fact]
    public async Task TheOlderOrderNeitherCollectsNorReads()
    {
        _store.Daily["PETR4"] = Stored("PETR4", (Last, 11.5, 11));
        Assert.Null(await Market("yahoo").CollectDailyClosesAsync(["PETR4"], default));
        Assert.Null(await Market("yahoo").GetTradedClosesAsync(["PETR4"], default));
        Assert.Empty(_net.Asked);
        Assert.Empty(_store.DailyReads);
    }

    [Fact]
    public void TheDocumentHasTheAdjustedCloseOnlyWhenThereIsOne()
    {
        var payload = FirestoreSharedMarketRepository.DailyClosesPayload(Stored("PETR4", (Last, 11.5, 11)));
        payload["closes"] = ((Dictionary<string, double>)payload["closes"]).ToDictionary(c => c.Key, c => (object)c.Value);
        payload["adjusted"] = ((Dictionary<string, double>)payload["adjusted"]).ToDictionary(c => c.Key, c => (object)c.Value);
        var read = FirestoreSharedMarketRepository.ParseDailyCloses("PETR4", payload)!;
        Assert.Equal((11.5, 11d), (read.Closes[Last], read.Adjusted![Last]));

        Assert.False(FirestoreSharedMarketRepository.DailyClosesPayload(new("TESOURO", "BRL", "x", new Dictionary<DateOnly, double>())).ContainsKey("adjusted"));
        payload.Remove("adjusted");
        Assert.Null(FirestoreSharedMarketRepository.ParseDailyCloses("PETR4", payload)!.Adjusted);
    }

    [Fact]
    public void OnlyMonthsOfTheOfficialFileAboveHalfAPercentAreDifferences()
    {
        var row = ClosesComparisonReader.Compare("PETR4", new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero),
            new Dictionary<string, double> { ["2026-08"] = 10, ["2026-09"] = 100, ["2026-10"] = 10, ["2026-11"] = 10 },
            new Dictionary<string, string> { ["2026-08"] = "legacy", ["2026-09"] = "b3.raw", ["2026-10"] = "b3.raw", ["2026-11"] = "b3.raw" },
            new Dictionary<string, double> { ["2026-07"] = 1, ["2026-08"] = 20, ["2026-09"] = 100.5, ["2026-10"] = 9.9, ["2026-11"] = 10 });
        Assert.Equal(("PETR4", "2026-12-31T09:00:00.0000000Z", 3, "2026-09", "2026-11"), (row.Ticker, row.Since, row.Months, row.From, row.Through));
        Assert.Equal(new CloseDifference("2026-10", 10, 9.9, -1), Assert.Single(row.Differences));
    }
}
