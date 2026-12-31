using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

/// The feed adds the last price to the end of an intraday series. After the session it is the closing auction.
public class ClosingAuctionTests
{
    private sealed record Session(string Zone, string Open, string Close);
    private static readonly Session B3 = new("America/Sao_Paulo", "10:00", "17:00");
    private static readonly Session Nyse = new("America/New_York", "09:30", "16:00");
    private static readonly Session Coin = new("UTC", "00:00", "23:59");

    private sealed class Feed(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static long At(Session session, string time)
    {
        var local = DateTime.ParseExact(time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(session.Zone);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUnixTimeSeconds();
    }

    private static CandleBar Bar(Session session, string time, double open, double high, double low, double close, long volume) =>
        new(At(session, time), open, high, low, close, volume);

    private static CandleBar Flat(Session session, string time, double price) => Bar(session, time, price, price, price, price, 0);

    /// The feed describes the session of `day`, which may be later than the last bar.
    private static async Task<CandleResponsePayload> Read(Session session, string day, string interval, params CandleBar[] bars)
    {
        var body = JsonSerializer.Serialize(new
        {
            chart = new
            {
                result = new[]
                {
                    new
                    {
                        meta = new
                        {
                            symbol = "TEST", currency = "BRL", exchangeTimezoneName = session.Zone, regularMarketPrice = bars[^1].Close,
                            currentTradingPeriod = new
                            {
                                regular = new { start = At(session, $"{day} {session.Open}:00"), end = At(session, $"{day} {session.Close}:00") }
                            }
                        },
                        timestamp = bars.Select(b => b.Time),
                        indicators = new
                        {
                            quote = new[]
                            {
                                new
                                {
                                    open = bars.Select(b => b.Open), high = bars.Select(b => b.High), low = bars.Select(b => b.Low),
                                    close = bars.Select(b => b.Close), volume = bars.Select(b => b.Volume)
                                }
                            }
                        }
                    }
                }
            }
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(new StubHttpClientFactory(new Feed(body)), cache, null, brapiToken: () => null,
            sources: new MarketSourcePolicy(() => "yahoo"));
        return (await market.GetCandlesAsync("AAPL", "1mo", interval, default))!;
    }

    [Theory]
    [InlineData(41.80, 41.80, 41.62)]
    [InlineData(41.50, 41.73, 41.50)]
    [InlineData(41.70, 41.73, 41.62)]
    public async Task TheAuctionBecomesTheCloseOfTheLastBarOfTheSession(double auction, double high, double low)
    {
        var series = await Read(B3, "2026-12-30", "1h",
            Bar(B3, "2026-12-30 15:00:00", 41.73, 41.79, 41.65, 41.66, 5000),
            Bar(B3, "2026-12-30 16:00:00", 41.65, 41.73, 41.62, 41.68, 1400),
            Flat(B3, "2026-12-30 17:00:00", auction));
        Assert.Equal(2, series.Bars.Count);
        Assert.Equal(Bar(B3, "2026-12-30 16:00:00", 41.65, high, low, auction, 1400), series.Bars[^1]);
        // The change of the period keeps ending at the official close.
        Assert.Equal(MarketProxyService.Change(auction, 41.66), series.SeriesChangePct);
    }

    [Theory]
    [InlineData("5m", "16:55:00")]
    [InlineData("15m", "16:45:00")]
    [InlineData("60m", "16:00:00")]
    public async Task EveryIntradayIntervalJoinsIt(string interval, string last)
    {
        // An index has no volume in any bar.
        var series = await Read(B3, "2026-12-30", interval, Bar(B3, "2026-12-30 " + last, 100, 102, 99, 101, 0),
            Flat(B3, "2026-12-30 17:00:00", 103));
        Assert.Equal(Bar(B3, "2026-12-30 " + last, 100, 103, 99, 103, 0), Assert.Single(series.Bars));
    }

    [Fact]
    public async Task ItIsStillJoinedWhenTheFeedAlreadyDescribesTheNextSession()
    {
        var series = await Read(B3, "2027-01-04", "1h", Bar(B3, "2026-12-30 16:00:00", 100, 102, 99, 101, 7),
            Flat(B3, "2026-12-30 17:00:00", 103));
        Assert.Equal(103, Assert.Single(series.Bars).Close);
    }

    [Fact]
    public async Task TheCloseInNewYorkIsJoinedAcrossAChangeOfTheClock()
    {
        // The clock goes back between the Friday close and the Monday session.
        var series = await Read(Nyse, "2026-11-02", "1h", Bar(Nyse, "2026-10-30 15:30:00", 100, 102, 99, 101, 7),
            Flat(Nyse, "2026-10-30 16:00:00", 103));
        Assert.Equal((103, 7), (Assert.Single(series.Bars).Close, series.Bars[0].Volume));
    }

    public static TheoryData<string, string> Unchanged => new()
    {
        { "us open session", "1h" }, { "coin", "1h" }, { "coin at the end of the day", "1h" }, { "middle of the series", "1h" },
        { "first of a day", "1h" }, { "traded after the end", "1h" }, { "moved after the end", "1h" }, { "daily", "1d" }
    };

    [Theory]
    [MemberData(nameof(Unchanged))]
    public async Task NothingElseIsJoined(string name, string interval)
    {
        var (session, day, bars) = name switch
        {
            "us open session" => (Nyse, "2026-12-31", new[] { Bar(Nyse, "2026-12-31 14:30:00", 10, 12, 9, 11, 7), Flat(Nyse, "2026-12-31 14:57:50", 13) }),
            "coin" => (Coin, "2026-12-31", [Bar(Coin, "2026-12-31 19:00:00", 10, 12, 9, 11, 0), Flat(Coin, "2026-12-31 19:57:52", 13)]),
            "coin at the end of the day" => (Coin, "2026-12-31", [Bar(Coin, "2026-12-31 23:00:00", 10, 12, 9, 11, 0), Flat(Coin, "2026-12-31 23:59:20", 13)]),
            // A paper that did not trade in that hour.
            "middle of the series" => (B3, "2026-12-30", [Bar(B3, "2026-12-30 14:00:00", 10, 12, 9, 11, 7), Flat(B3, "2026-12-30 15:00:00", 13), Bar(B3, "2026-12-30 16:00:00", 13, 14, 12, 13, 7)]),
            "first of a day" => (B3, "2026-12-30", [Bar(B3, "2026-12-29 16:00:00", 10, 12, 9, 11, 7), Flat(B3, "2026-12-30 17:00:00", 13)]),
            "traded after the end" => (B3, "2026-12-30", [Bar(B3, "2026-12-30 16:00:00", 10, 12, 9, 11, 7), Bar(B3, "2026-12-30 17:00:00", 13, 13, 13, 13, 5)]),
            "moved after the end" => (B3, "2026-12-30", [Bar(B3, "2026-12-30 16:00:00", 10, 12, 9, 11, 0), Bar(B3, "2026-12-30 17:00:00", 11, 13, 11, 13, 0)]),
            _ => (B3, "2026-12-30", new[] { Bar(B3, "2026-12-30 10:00:00", 10, 12, 9, 11, 7), Flat(B3, "2026-12-30 17:00:00", 13) })
        };
        Assert.Equal(bars, (await Read(session, day, interval, bars)).Bars);
    }
}
