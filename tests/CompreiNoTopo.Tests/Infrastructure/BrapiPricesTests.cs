using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Prices and candles of B3 with brapi asked first, Yahoo next and the last value kept after both.
public sealed class BrapiPricesTests : IDisposable
{
    // A Wednesday, 11h30 in São Paulo.
    private static readonly DateTimeOffset Trading = new(2026, 12, 16, 14, 30, 0, TimeSpan.Zero);
    private readonly List<MemoryCache> _caches = [];

    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Net(Clock clock) : HttpMessageHandler
    {
        private readonly List<Uri> _asked = [];
        public HashSet<string> Unknown { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool YahooDown { get; set; }
        /// The lowest open of the feed. An index of funds below 500 is refused.
        public int YahooOpen { get; set; } = 20;
        public double TradeAge { get; set; } = 16;
        public double? Price { get; set; } = 10;
        public string Bars { get; set; } = "[" + Bar(3, 12) + "," + Bar(2, 11) + "," + Bar(1, 10) + "]";
        /// What the provider writes for a symbol, when it is not the one asked.
        public Func<string, string> Requested { get; set; } = s => s;
        public Func<string, string> Resolved { get; set; } = s => s;

        public static string Bar(long time, double close) => string.Create(CultureInfo.InvariantCulture,
            $"{{\"date\":{time},\"open\":{close - 1},\"high\":{close + 1},\"low\":{close - 2},\"close\":{close},\"volume\":5,\"adjustedClose\":{close / 2},\"rawClose\":{close * 2}}}");

        public Uri[] Brapi { get { lock (_asked) return [.. _asked.Where(u => u.Host == "brapi.dev")]; } }
        public Uri[] Quotes => [.. Brapi.Where(u => u.AbsolutePath == "/api/v2/stocks/quote")];
        public Uri[] History => [.. Brapi.Where(u => u.AbsolutePath == "/api/v2/stocks/historical")];
        public string[] Yahoo { get { lock (_asked) return [.. _asked.Where(u => u.Host != "brapi.dev").Select(u => Uri.UnescapeDataString(u.Segments[^1]))]; } }
        public string[] Order { get { lock (_asked) return [.. _asked.Select(u => u.Host == "brapi.dev" ? "brapi" : "yahoo")]; } }
        public static string[] Symbols(Uri uri) => Uri.UnescapeDataString(uri.Query).Split("symbols=")[1].Split('&')[0].Split(',');

        /// When set, the provider only answers after it.
        public TaskCompletionSource? Gate { get; set; }
        public double? Open { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_asked) _asked.Add(request.RequestUri!);
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            return await AnswerAsync(request.RequestUri!);
        }

        private Task<HttpResponseMessage> AnswerAsync(Uri uri)
        {
            if (uri.Host != "brapi.dev")
                return Task.FromResult(YahooDown ? new(HttpStatusCode.BadGateway) : Json("{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"BRL\"," +
                    "\"symbol\":\"" + Uri.UnescapeDataString(uri.Segments[^1]) + "\",\"previousClose\":" + YahooOpen + ",\"regularMarketPrice\":" + (YahooOpen + 2) + "}," +
                    "\"timestamp\":[1,2],\"indicators\":{\"quote\":[{\"open\":[" + YahooOpen + "," + (YahooOpen + 1) + "],\"high\":[" +
                    (YahooOpen + 2) + "," + (YahooOpen + 3) + "],\"low\":[" + (YahooOpen - 1) + "," + YahooOpen + "],\"close\":[" +
                    (YahooOpen + 1) + "," + (YahooOpen + 2) + "],\"volume\":[1,1]}]}}]}}"));
            if (Status != HttpStatusCode.OK) return Task.FromResult(Json("{\"error\":true}", Status));
            if (!uri.AbsolutePath.StartsWith("/api/v2/stocks/", StringComparison.Ordinal)) return Task.FromResult(Json("{\"results\":[{\"regularMarketPrice\":7}]}"));
            var quote = uri.AbsolutePath.EndsWith("/quote", StringComparison.Ordinal);
            var data = quote
                ? JsonSerializer.Serialize(new
                {
                    longName = "Nome",
                    currency = "BRL",
                    regularMarketPrice = Price,
                    regularMarketOpen = Open,
                    regularMarketChangePercent = 1.234,
                    regularMarketPreviousClose = 9.5,
                    regularMarketDayHigh = 10.5,
                    regularMarketDayLow = 9.1,
                    regularMarketTime = clock.Now.AddMinutes(-TradeAge)
                })
                : "{\"usedInterval\":\"1d\",\"historicalDataPrice\":" + Bars + "}";
            return Task.FromResult(Json("{\"results\":[" + string.Join(',', Symbols(uri).Where(s => !Unknown.Contains(s)).Select(s =>
                $"{{\"requestedSymbol\":\"{Requested(s)}\",\"symbol\":\"{Resolved(s)}\",\"changed\":false,\"data\":{data}}}")) + "]}"));
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private MarketProxyService Market(Net net, Clock clock, string? primary = "brapi", string? key = "test-key",
        InMemorySharedMarketRepository? repo = null, ISettings? settings = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(new StubHttpClientFactory(net), cache, repo, brapiToken: () => key,
            sources: new MarketSourcePolicy(() => primary), clock: clock, settings: settings);
    }

    private static string[] Tickers(int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"T{(char)('A' + i / 26)}S{(char)('A' + i % 26)}3")];

    // Quotes

    [Fact]
    public async Task FortyFiveTickersMakeThreeRequestsOfPricesAndThreeOfTheSeries()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var repo = new InMemorySharedMarketRepository();
        var quotes = await Market(net, clock, repo: repo).GetQuotesAsync(Tickers(45), default);
        Assert.Equal(45, quotes.Count);
        Assert.All(quotes.Values, q => Assert.Equal("brapi", q.Source));
        Assert.Equal([5, 20, 20], net.Quotes.Select(u => Net.Symbols(u).Length).Order());
        Assert.Equal(3, net.History.Length);
        Assert.All(net.History, u => Assert.Contains("range=5d&interval=1d", u.Query, StringComparison.Ordinal));
        Assert.Empty(net.Yahoo);
        Assert.Equal((6, 3), (repo.Spend!.Sent, repo.Spend.Quotes));
    }

    [Fact]
    public async Task TheFieldsOfTheQuoteAreTheOnesOfTheProvider()
    {
        var clock = new Clock(Trading);
        var quote = (await Market(new Net(clock), clock).GetQuotesAsync(["petr4.sa"], default))["PETR4.SA"];
        Assert.Equal(("PETR4.SA", 10d, 1.23, "BRL"), (quote.Ticker, quote.Price, quote.ChangePct, quote.Currency));
        Assert.Equal(9.5, quote.Clock!.PreviousClose);
        Assert.Equal(Trading.AddMinutes(-16), DateTimeOffset.Parse(quote.Clock.TradedAt!, CultureInfo.InvariantCulture));
        Assert.Equal(("brapi", "REGULAR", true), (quote.Clock.Source, quote.Clock.Session, quote.Clock.Operational));
        Assert.Equal(new double[] { 10, 11, 12 }, quote.Sparkline);
    }

    [Fact]
    public async Task OnlyTheTickerThatIsMissingGoesToYahooAndIsNotInsistedOn()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Unknown = { "VALE3" } };
        var market = Market(net, clock);
        for (var poll = 0; poll < 2; poll++)
        {
            var quotes = await market.GetQuotesAsync(["PETR4", "VALE3"], default);
            Assert.Equal(("brapi", "yahoo"), (quotes["PETR4"].Source, quotes["VALE3"].Source));
            Assert.Equal(22, quotes["VALE3"].Price);
            _caches[0].Remove("quote:VALE3"); // the short cache of the feed expiring between polls
        }
        Assert.All(net.Yahoo, s => Assert.Equal("VALE3.SA", s));
        Assert.Single(net.Quotes);
    }

    [Fact]
    public async Task ARefusalPausesTheProviderAndYahooAnswers()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Status = HttpStatusCode.TooManyRequests };
        var market = Market(net, clock);
        Assert.Equal("yahoo", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
        Assert.True(market.BrapiPaused(true));
        var sent = net.Brapi.Length;
        Assert.Equal("yahoo", (await market.GetQuotesAsync(["VALE3"], default))["VALE3"].Source);
        Assert.Equal("yahoo", (await market.GetCandlesAsync("VALE3", "1y", "1d", default))!.Clock!.Source);
        Assert.Equal(sent, net.Brapi.Length);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(40, false)]
    public async Task APriceOlderThanThirtyMinutesIsNotOperational(double age, bool operational)
    {
        var clock = new Clock(Trading);
        var quote = (await Market(new Net(clock) { TradeAge = age }, clock).GetQuotesAsync(["PETR4"], default))["PETR4"];
        Assert.Equal(operational, quote.Clock!.Operational);
    }

    [Fact]
    public async Task APriceStopsBeingOperationalWhileItIsKept()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { TradeAge = 29 };
        var market = Market(net, clock);
        Assert.True((await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Clock!.Operational);
        clock.Now += TimeSpan.FromSeconds(90);
        Assert.False((await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Clock!.Operational);
        Assert.Single(net.Quotes);
    }

    /// In the session until the turn of the five minutes and twenty seconds more; outside it for half an hour, or until it opens.
    [Theory]
    [InlineData("2026-12-16T14:30:00Z", 319, 1)]
    [InlineData("2026-12-16T14:30:00Z", 320, 2)]
    [InlineData("2026-12-16T14:34:50Z", 29, 1)]
    [InlineData("2026-12-16T14:34:50Z", 30, 2)]
    [InlineData("2026-12-16T22:00:00Z", 1799, 1)]
    [InlineData("2026-12-16T22:00:00Z", 1800, 2)]
    [InlineData("2026-12-19T14:30:00Z", 1799, 1)] // a Saturday
    [InlineData("2026-12-16T12:50:00Z", 599, 1)]
    [InlineData("2026-12-16T12:50:00Z", 600, 2)] // the session opened meanwhile
    public async Task APriceIsKeptUntilTheProviderHasAnother(string at, int seconds, int asked)
    {
        var clock = new Clock(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture));
        var net = new Net(clock);
        var market = Market(net, clock);
        await market.GetQuotesAsync(["PETR4"], default);
        clock.Now += TimeSpan.FromSeconds(seconds);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Equal(asked, net.Quotes.Length);
    }

    [Fact]
    public async Task ThePricesOfTheSameWindowAreDueTogetherAndOnlyTheDueOnesAreAsked()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var market = Market(net, clock);
        var tickers = Tickers(45);
        var first = await market.GetQuotesAsync(tickers[..25], default);
        clock.Now += TimeSpan.FromMinutes(1);
        await market.GetQuotesAsync(tickers[..30], default);
        // Twenty five were kept, with the instant of their own reading.
        Assert.Equal([5, 5, 20], net.Quotes.Select(u => Net.Symbols(u).Length).Order());
        Assert.Equal(first[tickers[0]].UpdatedAt, (await market.GetQuotesAsync(tickers[..30], default))[tickers[0]].UpdatedAt);
        await market.GetQuotesAsync(tickers, default);
        Assert.Equal(4, net.Quotes.Length);
        await market.GetQuotesAsync(tickers, default);
        Assert.Equal(4, net.Quotes.Length);
        clock.Now = Trading.AddSeconds(321);
        await market.GetQuotesAsync(tickers, default);
        Assert.Equal(7, net.Quotes.Length);
    }

    [Fact]
    public async Task ReadersAtTheSameTimeShareTheRequestsAndOneThatLeavesDoesNotStopThem()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var market = Market(net, clock);
        using var leaves = new CancellationTokenSource();
        var gone = market.GetQuotesAsync(Tickers(45), leaves.Token);
        var stays = market.GetQuotesAsync(Tickers(45), default);
        var candles = new[] { market.GetCandlesAsync("PETR4", "5y", "1d", default), market.GetCandlesAsync("PETR4.SA", "5y", "1d", default) };
        for (var i = 0; i < 200 && net.Brapi.Length < 8; i++) await Task.Delay(10);
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        net.Gate.SetResult();
        Assert.Equal(45, (await stays).Count);
        Assert.Equal(["PETR4", "PETR4.SA"], (await Task.WhenAll(candles)).Select(c => c!.Symbol));
        // Three of prices and three of the last closes, and for the chart one of each.
        Assert.Equal((4, 4), (net.Quotes.Length, net.History.Length));
    }

    [Fact]
    public async Task AFailureIsAskedAgainBeforeTheWindowEnds()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Status = HttpStatusCode.BadGateway };
        var market = Market(net, clock);
        await market.GetQuotesAsync(["PETR4"], default);
        var sent = net.Quotes.Length;
        clock.Now += TimeSpan.FromSeconds(119);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Equal(sent, net.Quotes.Length);
        clock.Now += TimeSpan.FromSeconds(1);
        net.Status = HttpStatusCode.OK;
        _caches[0].Remove("quote:PETR4");
        Assert.Equal("brapi", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
    }

    [Fact]
    public async Task AChangeOfTheSettingsIsWorthWithoutARestart()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var store = new MemorySettingsStore();
        ISettings settings = new PlatformSettings(store, _ => null, clock, NullLogger<PlatformSettings>.Instance);
        var market = Market(net, clock, settings: settings);
        await market.GetQuotesAsync(["PETR4"], default);
        clock.Now += TimeSpan.FromSeconds(141);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Single(net.Quotes);
        store.Set("market.quote.openSeconds", 120m);
        settings.Accept(store.Stored);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Equal(2, net.Quotes.Length);
        Assert.Single(net.History);
        store.Set("market.sparklineSeconds", 900m);
        settings.Accept(store.Stored);
        clock.Now += TimeSpan.FromSeconds(900);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Equal(2, net.History.Length);
    }

    [Fact]
    public async Task ADateClosedInTheSettingsStopsThePrices()
    {
        var clock = new Clock(Trading);
        var store = new MemorySettingsStore();
        store.Set("session.b3.extraClosedDates", new object[] { "2026-12-16" });
        ISettings settings = new PlatformSettings(store, _ => null, clock, NullLogger<PlatformSettings>.Instance);
        settings.Accept(store.Stored);
        var net = new Net(clock);
        var market = Market(net, clock, settings: settings);
        Assert.Equal("CLOSED", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Clock!.Session);
        clock.Now += TimeSpan.FromMinutes(29);
        await market.GetQuotesAsync(["PETR4"], default);
        Assert.Single(net.Quotes);
    }

    [Fact]
    public async Task TheQueryOfQuotesGivesTheWholeListToTheProvider()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var page = await new QueryMarketQuotes(Market(net, clock), clock).ExecuteAsync(Tickers(60), default);
        Assert.Equal((60, 60), (page.LiveCount, page.RequestedCount));
        Assert.Equal([20, 20, 20], net.Quotes.Select(u => Net.Symbols(u).Length));
    }

    [Fact]
    public async Task TheProfileDoesNotRepeatThePriceOfItsCandles()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        await Market(net, clock).GetDynamicAssetProfileAsync("PETR4", default);
        Assert.Single(net.Quotes);
    }

    [Theory]
    [InlineData("2026-12-16T22:00:00Z", "CLOSED")]
    [InlineData("2026-12-16T12:00:00Z", "PRE")]
    [InlineData("2026-12-19T14:30:00Z", "CLOSED")]
    [InlineData("2026-12-16T21:20:00Z", "CLOSED")]
    [InlineData("2026-12-16T13:05:00Z", "unknown")] // the price is from before the opening, as on a holiday
    public async Task OutsideTheSessionNoPriceIsOperational(string at, string session)
    {
        var clock = new Clock(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture));
        var quote = (await Market(new Net(clock), clock).GetQuotesAsync(["PETR4"], default))["PETR4"];
        Assert.Equal((session, false), (quote.Clock!.Session, quote.Clock.Operational));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    public async Task APriceThatIsAbsentIsNeverZero(double? price)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Price = price, YahooDown = true };
        Assert.Empty(await Market(net, clock).GetQuotesAsync(["PETR4"], default));
        net.YahooDown = false;
        Assert.Equal("yahoo", (await Market(net, clock).GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
    }

    [Fact]
    public async Task WithoutAnySourceTheLastPriceIsServedWithItsDateEvenByANewProcess()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var repo = new InMemorySharedMarketRepository();
        var market = Market(net, clock, repo: repo);
        var first = (await market.GetQuotesAsync(["PETR4"], default))["PETR4"];
        net.Status = HttpStatusCode.BadGateway;
        net.YahooDown = true;
        clock.Now += TimeSpan.FromHours(1);
        foreach (var process in new[] { market, Market(net, clock, repo: repo) })
        {
            var last = (await process.GetQuotesAsync(["PETR4"], default))["PETR4"];
            Assert.Equal((10d, "brapi", first.UpdatedAt), (last.Price, last.Source, last.UpdatedAt));
            Assert.False(last.Clock!.Operational);
        }
        Assert.Empty(await market.GetQuotesAsync(["VALE3"], default));
    }

    [Fact]
    public async Task ARowOfAnotherAssetIsNotUsed()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Resolved = _ => "VALE3" };
        var market = Market(net, clock);
        Assert.Equal("yahoo", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
        Assert.Equal("yahoo", (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!.Clock!.Source);
    }

    [Fact]
    public async Task WhatIsNotOfB3NeverGoesToTheProvider()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var market = Market(net, clock);
        await market.GetQuotesAsync(["AAPL", "BTC", "USDBRL=X", "^GSPC"], default);
        await market.GetCandlesAsync("AAPL", "1y", "1d", default);
        Assert.Empty(net.Brapi);
    }

    [Theory]
    [InlineData("yahoo", "test-key")]
    [InlineData("brapi", null)]
    public async Task YahooIsFirstByConfigurationAndWithoutTheKey(string primary, string? key)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var market = Market(net, clock, primary, key);
        Assert.Equal("yahoo", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
        Assert.Equal("yahoo", (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!.Clock!.Source);
        Assert.Empty(net.Brapi);

        // Only the older order has the provider after the feed.
        net.YahooDown = true;
        await market.GetQuotesAsync(["VALE3"], default);
        Assert.Equal(primary == "yahoo", net.Order.Contains("brapi"));
    }

    // Candles

    [Fact]
    public async Task DailyCandlesAskForTheRawPriceAndUseTheScaleOfTheFeed()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var series = (await Market(net, clock).GetCandlesAsync("PETR4.SA", "1y", "1d", default))!;
        Assert.Contains("range=1y&interval=1d&includeRaw=true", Assert.Single(net.History).Query, StringComparison.Ordinal);
        Assert.Equal(("PETR4.SA", "PETR4", "Nome", "BRL"), (series.Symbol, series.ResolvedSymbol, series.Name, series.Currency));
        // In time order, adjusted by splits and not by dividends.
        Assert.Equal([new(1, 9, 11, 8, 10, 5), new(2, 10, 12, 9, 11, 5), new(3, 11, 13, 10, 12, 5)], series.Bars);
        Assert.Equal((10d, 9.5, 1.23), (series.RegularMarketPrice, series.PreviousClose, series.ChangePct));
        Assert.Equal((10.5, 9.1, 20d), (series.DayHigh, series.DayLow, series.SeriesChangePct));
        Assert.Equal(("brapi", true), (series.Clock!.Source, series.Clock.Operational));
        Assert.Empty(net.Yahoo);
    }

    /// Every pair the app asks for. It refuses a series whose range or interval is not the one it asked.
    [Theory]
    [InlineData("PETR4", "1d", "5m", "brapi")]
    [InlineData("PETR4", "5d", "15m", "brapi")]
    [InlineData("PETR4", "1mo", "1h", "yahoo")]
    [InlineData("PETR4", "3mo", "1d", "brapi")]
    [InlineData("PETR4", "6mo", "1d", "brapi")]
    [InlineData("PETR4", "1y", "1d", "brapi")]
    [InlineData("PETR4", "5y", "1wk", "brapi")]
    [InlineData("PETR4", "5y", "1d", "brapi")]
    [InlineData("^BVSP", "1d", "5m", "brapi")]
    [InlineData("^BVSP", "5d", "15m", "brapi")]
    [InlineData("^BVSP", "1mo", "1h", "yahoo")]
    [InlineData("^BVSP", "3mo", "1d", "brapi")]
    [InlineData("^BVSP", "5y", "1wk", "brapi")]
    [InlineData("IFIX", "1d", "5m", "yahoo")]
    [InlineData("IFIX", "5d", "15m", "yahoo")]
    [InlineData("IFIX", "1mo", "1h", "yahoo")]
    [InlineData("IFIX", "3mo", "1d", "brapi")]
    [InlineData("IFIX", "6mo", "1d", "brapi")]
    [InlineData("IFIX", "1y", "1d", "brapi")]
    [InlineData("IFIX", "5y", "1wk", "brapi")]
    public async Task TheSeriesHasTheRangeAndTheIntervalTheAppAskedFor(string symbol, string range, string interval, string source)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { YahooOpen = 3600, Price = 3600, Bars = "[" + Net.Bar(2, 3639) + "," + Net.Bar(1, 3607) + "]" };
        var series = (await Market(net, clock).GetCandlesAsync(symbol, range, interval, default))!;
        Assert.Equal((symbol, range, interval), (series.Symbol, series.Range, series.Interval));
        Assert.Equal((source, interval is "5m" or "15m" or "1h"), (series.Clock!.Source, series.IsIntraday));
        Assert.Equal(2, series.Bars.Count);
        // What the provider does not have is not asked to it.
        Assert.Equal(source == "brapi" ? 1 : 0, net.History.Length);
        Assert.All(net.History, u => Assert.Contains($"range={range}&interval={interval}", u.Query, StringComparison.Ordinal));
        Assert.Equal(source == "yahoo", net.Yahoo.Length > 0);
    }

    [Theory]
    [InlineData("PETR4", "1mo", "60m")]
    [InlineData("PETR4", "ytd", "1h")]
    [InlineData("IFIX", "5d", "15m")]
    public async Task TheDailySeriesIsOnlyForWhenNoSourceHasTheIntervalAsked(string symbol, string range, string interval)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { YahooDown = true, YahooOpen = 3600, Price = 3600, Bars = "[" + Net.Bar(2, 3639) + "," + Net.Bar(1, 3607) + "]" };
        var market = Market(net, clock);
        var daily = (await market.GetCandlesAsync(symbol, range, interval, default))!;
        Assert.Equal((range, "1d", false, "brapi"), (daily.Range, daily.Interval, daily.IsIntraday, daily.Clock!.Source));
        Assert.Equal("yahoo", net.Order[0]);
        Assert.Contains($"range={range}&interval=1d&includeRaw=true", Assert.Single(net.History).Query, StringComparison.Ordinal);

        // The daily series that is kept does not take the place of the feed when it is back.
        net.YahooDown = false;
        var back = (await market.GetCandlesAsync(symbol, range, interval, default))!;
        Assert.Equal((interval, true, "yahoo"), (back.Interval, back.IsIntraday, back.Clock!.Source));
    }

    [Fact]
    public async Task TheYearToDateIsStillIntradayInItsFirstWeek()
    {
        var clock = new Clock(new(2026, 1, 6, 14, 30, 0, TimeSpan.Zero));
        Assert.True((await Market(new Net(clock), clock).GetCandlesAsync("PETR4", "ytd", "1h", default))!.IsIntraday);
    }

    [Theory]
    [InlineData("IFIX")]
    [InlineData("^IFIX")]
    [InlineData("IDIV")]
    [InlineData("SMLL")]
    public async Task AnIndexWithOnlyTheCloseIsServedWithoutAnEstimatedHighOrLow(string index)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock)
        {
            Price = 3600,
            Requested = s => s + ".SA",
            Resolved = s => s + ".SA",
            Bars = "[{\"date\":2,\"open\":null,\"high\":null,\"low\":null,\"close\":3639.01,\"volume\":null},{\"date\":1,\"close\":3607.95}]"
        };
        var market = Market(net, clock);
        var series = (await market.GetCandlesAsync(index, "5d", "1d", default))!;
        Assert.Equal([new(1, 3607.95, 3607.95, 3607.95, 3607.95, 0), new(2, 3639.01, 3639.01, 3639.01, 3639.01, 0)], series.Bars);
        Assert.Equal(("1d", false, BrapiSymbols.Canonical(index)), (series.Interval, series.IsIntraday, series.ResolvedSymbol));
        Assert.Equal("brapi", (await market.GetQuotesAsync([index], default))[index].Source);
        Assert.Empty(net.Yahoo);
    }

    [Fact]
    public async Task TheMainIndexKeepsItsNameAndItsIntraday()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var series = (await Market(net, clock).GetCandlesAsync("^BVSP", "1d", "5m", default))!;
        Assert.Equal(("^BVSP", true, "brapi"), (series.ResolvedSymbol, series.IsIntraday, series.Clock!.Source));
        Assert.Equal(["^BVSP"], Net.Symbols(Assert.Single(net.History)));
    }

    [Fact]
    public async Task TheFundIndexBelowFiveHundredIsRefused()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { YahooDown = true };
        var market = Market(net, clock);
        Assert.Empty(await market.GetQuotesAsync(["IFIX"], default));
        Assert.Null(await market.GetCandlesAsync("IFIX", "1y", "1d", default));
    }

    [Fact]
    public async Task AnIndexIsAskedToYahooOnlyByItsNameInB3()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Unknown = { "SMLL", "IDIV" } };
        var market = Market(net, clock);
        // The bare codes are other assets, listed abroad.
        await market.GetQuotesAsync(["SMLL"], default);
        await market.GetCandlesAsync("IDIV", "1y", "1d", default);
        Assert.Equal(["SMLL.SA", "IDIV.SA"], net.Yahoo);
    }

    [Fact]
    public async Task WithoutAnySourceTheLastCandlesAreServedWithTheirDate()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var market = Market(net, clock);
        var first = (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!;
        net.Status = HttpStatusCode.BadGateway;
        net.YahooDown = true;
        clock.Now += TimeSpan.FromMinutes(31);
        var last = (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!;
        Assert.Equal((first.FetchedAt, 3, false), (last.FetchedAt, last.Bars.Count, last.Clock!.Operational));
        Assert.Null(await market.GetCandlesAsync("PETR4", "5y", "1d", default));
    }

    /// Days in the session wait for half an hour; the minutes follow the window of the prices.
    [Theory]
    [InlineData("2026-12-16T14:30:00Z", "1y", "1d", 1799, 1)]
    [InlineData("2026-12-16T14:30:00Z", "1y", "1d", 1800, 2)]
    [InlineData("2026-12-16T14:30:00Z", "1d", "5m", 319, 1)]
    [InlineData("2026-12-16T14:30:00Z", "1d", "5m", 320, 2)]
    [InlineData("2026-12-16T22:00:00Z", "5y", "1d", 600, 1)]
    [InlineData("2026-12-16T22:00:00Z", "5y", "1wk", 53999, 1)]
    [InlineData("2026-12-16T22:00:00Z", "5y", "1d", 54000, 2)] // ten in the morning
    [InlineData("2026-12-18T22:00:00Z", "5y", "1d", 172800, 1)] // the weekend
    [InlineData("2026-12-16T22:00:00Z", "1d", "5m", 1800, 2)]
    public async Task ASeriesIsKeptWhileItsBarsDoNotChange(string at, string range, string interval, int seconds, int asked)
    {
        var clock = new Clock(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture));
        var net = new Net(clock);
        var market = Market(net, clock);
        await market.GetCandlesAsync("PETR4", range, interval, default);
        clock.Now += TimeSpan.FromSeconds(seconds);
        await market.GetCandlesAsync("PETR4", range, interval, default);
        Assert.Equal(asked, net.History.Length);
    }

    private static long Midnight(int day) => new DateTimeOffset(2026, 12, day, 3, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    [Fact]
    public async Task TheBarOfTheDayFollowsThePriceKeptWithoutAnotherRequest()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Bars = "[" + Net.Bar(Midnight(16), 9.8) + "," + Net.Bar(Midnight(15), 8) + "]" };
        var market = Market(net, clock);
        var first = (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!;
        Assert.Equal(new(Midnight(16), 8.8, 10.8, 7.8, 10, 5), first.Bars[^1]);
        net.Price = 11.5;
        clock.Now += TimeSpan.FromMinutes(6);
        await market.GetQuotesAsync(["PETR4"], default);
        var (quotes, history) = (net.Quotes.Length, net.History.Length);
        clock.Now += TimeSpan.FromMinutes(7);
        var later = (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!;
        Assert.Equal(new(Midnight(16), 8.8, 11.5, 7.8, 11.5, 5), later.Bars[^1]);
        Assert.Equal((11.5, 2, 43.75), (later.RegularMarketPrice, later.Bars.Count, later.SeriesChangePct));
        Assert.Equal((quotes, history), (net.Quotes.Length, net.History.Length));
        // The history of the ledger has only what the series brought.
        Assert.Equal(9.8, (await market.GetDailyHistoryAsync("PETR4.SA", default))!.Bars[^1].Close);
    }

    [Theory]
    [InlineData(15, "1d", 2)] // the session before: today is added
    [InlineData(14, "1d", 1)] // a day is missing: nothing is made up
    [InlineData(15, "1wk", 1)] // the same week
    public async Task TheDayThatIsNotInTheSeriesYetComesFromTheQuote(int last, string interval, int bars)
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Open = 9.4, Bars = "[" + Net.Bar(Midnight(last), 9) + "]" };
        var series = (await Market(net, clock).GetCandlesAsync("PETR4", "5y", interval, default))!;
        Assert.Equal(bars, series.Bars.Count);
        if (interval == "1wk") Assert.Equal(10, series.Bars[0].Close);
        else if (bars == 2) Assert.Equal(new(Midnight(16), 9.4, 10.5, 9.1, 10, 0), series.Bars[1]);
        else Assert.Equal(9, series.Bars[0].Close);
    }

    // An extra holiday on Tuesday the 15th, which no rule knows.
    private sealed class Calendar : ITradingCalendar
    {
        public Task<CompreiNoTopo.Domain.Services.TradingSessions> ReadAsync(DateOnly around, CancellationToken ct) => Task.FromResult(new CompreiNoTopo.Domain.Services.TradingSessions(
            new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>> { [2026] = new Dictionary<DateOnly, TimeOnly?> { [new(2026, 12, 15)] = null } }));
    }

    [Fact]
    public async Task TheSessionBeforeTodayIsTheOneOfTheCalendar()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock) { Open = 9.4, Bars = "[" + Net.Bar(Midnight(14), 9) + "]" };
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        var market = new MarketProxyService(new StubHttpClientFactory(net), cache, brapiToken: () => "test-key",
            sources: new MarketSourcePolicy(() => "brapi"), clock: clock, calendar: new Calendar());
        // The calendar is read behind the first question.
        for (var i = 0; i < 100 && (await market.GetCandlesAsync("PETR4", "5y", "1d", default))!.Bars.Count < 2; i++) await Task.Delay(20);
        Assert.Equal(new(Midnight(16), 9.4, 10.5, 9.1, 10, 0), (await market.GetCandlesAsync("PETR4", "5y", "1d", default))!.Bars[1]);
    }

    [Fact]
    public async Task TheDailyHistoryOfALedgerTickerIsAcceptedWithoutAskingForThePrice()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        var market = Market(net, clock);
        Assert.Equal("PETR4", (await market.GetDailyHistoryAsync("PETR4.SA", default))!.ResolvedSymbol);
        Assert.Empty(net.Quotes);
        // The chart is not served without the price because of it.
        Assert.Equal(10, (await market.GetCandlesAsync("PETR4.SA", "1y", "1d", default))!.RegularMarketPrice);
    }

    [Fact]
    public async Task TheMonthlyCloseStaysWithTheFeedUntilItIsCompared()
    {
        var clock = new Clock(Trading);
        var net = new Net(clock);
        await Market(net, clock, primary: null).GetMonthlyClosesBatchAsync(["PETR4"], default);
        Assert.Empty(net.Brapi);
    }

    [Fact]
    public async Task TheDefaultOfPricesAndCandlesIsTheProvider()
    {
        var clock = new Clock(Trading);
        var market = Market(new Net(clock), clock, primary: null);
        Assert.Equal("brapi", (await market.GetQuotesAsync(["PETR4"], default))["PETR4"].Source);
        Assert.Equal("brapi", (await market.GetCandlesAsync("PETR4", "1y", "1d", default))!.Clock!.Source);
    }
}
