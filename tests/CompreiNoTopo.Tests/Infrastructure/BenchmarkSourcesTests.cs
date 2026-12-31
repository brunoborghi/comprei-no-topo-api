using System.Net;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Tests.Application;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Which source gives the monthly returns of each index.
public sealed class BenchmarkSourcesTests : IDisposable
{
    private static readonly DateOnly Month = new(2026, 11, 1);
    private static readonly string Key = Month.ToString("yyyy-MM");
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Table _table = new();

    public void Dispose()
    {
        _cache.Dispose();
        _table.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);
    }

    private sealed class Quotes(string? source, string currency = "BRL", Func<string, string>? resolved = null) : OfflineQuoteProvider
    {
        public override Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct)
        {
            static CandleBar Bar(DateOnly day, double close) =>
                new(new DateTimeOffset(day.ToDateTime(new(3, 0)), TimeSpan.Zero).ToUnixTimeSeconds(), close, close, close, close, 0);
            return Task.FromResult(source is null ? null : new CandleResponsePayload(symbol, resolved?.Invoke(symbol) ?? symbol, "", "B3", currency,
                null, null, null, null, null, range, interval, false, [Bar(Month.AddDays(-1), 1000), Bar(Month.AddMonths(1).AddDays(-1), 1100)], "")
            { Clock = new(source, null, null, "CLOSED", "", null, false) });
        }
    }

    // The monthly table of the site, with 2% in every month that is over.
    private sealed class Table : HttpMessageHandler, IHttpClientFactory
    {
        public int Asked;
        public bool Down;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked++;
            if (Down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            var months = "Jan Fev Mar Abr Mai Jun Jul Ago Set Out Nov Dez".Split(' ');
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("<tr><th>ANO</th><th></th>" + string.Concat(months.Select(m => $"<th>{m}</th>")) +
                    $"<th>No ano</th><th>Acumulado</th></tr><tr><td>{Month.Year}</td><td><span>IFIX - Índice</span></td>" +
                    string.Concat(Enumerable.Repeat("<td>2,00%</td>", 14)) + "</tr>")
            });
        }
    }

    private BenchmarkHistory History(Quotes quotes, string? primary = null) =>
        new(quotes, _table, _cache, NullLogger<BenchmarkHistory>.Instance, new MarketSourcePolicy(() => primary), new Clock());

    private static async Task<decimal?> Of(BenchmarkHistory history, string symbol) =>
        (await history.AllAsync(default)).Single(i => i.Symbol == symbol).ReturnsPct.TryGetValue(Key, out var value) ? value : null;

    [Fact]
    public async Task TheIndexOfFundsComesFromBrapiAndTheSiteIsNotAsked()
    {
        Assert.Equal(10m, await Of(History(new("brapi")), "IFIX"));
        Assert.Equal(0, _table.Asked);
    }

    [Theory]
    // Without brapi the site answers, even when the feed abroad has a series.
    [InlineData(null)]
    [InlineData("yahoo")]
    public async Task TheSiteIsTheReserveOfTheIndexOfFunds(string? source)
    {
        Assert.Equal(2m, await Of(History(new(source)), "IFIX"));
        Assert.Equal(1, _table.Asked);
    }

    [Fact]
    public async Task TheFeedAbroadIsTheLastOfTheThree()
    {
        _table.Down = true;
        Assert.Equal(10m, await Of(History(new("yahoo", resolved: s => s == "IFIX" ? "IFIX.SA" : s)), "IFIX"));
    }

    [Fact]
    public async Task TheOlderOrderAsksTheSiteFirst()
    {
        Assert.Equal(2m, await Of(History(new("brapi"), "yahoo"), "IFIX"));
        Assert.Equal(1, _table.Asked);
    }

    [Fact]
    public async Task DividendsAndSmallCapsAreAmongTheIndices()
    {
        var all = await History(new("brapi")).AllAsync(default);
        Assert.Equal(["^BVSP", "IFIX", "^GSPC", "^IXIC", "^DJI", "^FTSE", "^N225", "^GDAXI", "IDIV", "SMLL"], all.Select(i => i.Symbol));
        Assert.All(all.TakeLast(2), i => Assert.Equal(("BRL", 10m), (i.Currency, i.ReturnsPct[Key])));
    }

    [Fact]
    public async Task AFundAbroadWithTheSameCodeIsNotTheIndex()
    {
        var all = await History(new("yahoo", "USD"), "yahoo").AllAsync(default);
        Assert.All(all.TakeLast(2), i => Assert.Empty(i.ReturnsPct));
    }

    [Theory]
    [InlineData("brapi", "brapi ^BVSP")]
    [InlineData("yahoo", "Yahoo Finance ^BVSP")]
    public async Task TheRiskNamesTheSourceThatAnswered(string source, string label)
    {
        var inputs = await History(new(source)).ForRiskAsync(null, default);
        Assert.Equal(label, inputs.Ibov!.Source);
    }
}
