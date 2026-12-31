using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Which market is open, by the hours of the settings and the calendar of the exchange.
public sealed class MarketSessionsTests
{
    private readonly ManualClock _clock = new();
    private readonly MemorySettingsStore _store = new();

    private sealed class Calendar(TradingSessions sessions) : ITradingCalendar
    {
        public int Reads;
        public Exception? Failure;
        public Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Failure is null ? Task.FromResult(sessions) : Task.FromException<TradingSessions>(Failure);
        }
    }

    private static DateTimeOffset At(string instant) => DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture);

    private MarketSessions Sessions(ITradingCalendar? calendar = null, params (string Key, object Value)[] values)
    {
        foreach (var (key, value) in values) _store.Set(key, value);
        ISettings settings = new PlatformSettings(_store, _ => null, _clock, NullLogger<PlatformSettings>.Instance);
        settings.Accept(_store.Stored);
        return new(settings, _clock, calendar);
    }

    [Theory]
    [InlineData("BTC-USD", Market.Crypto)]
    [InlineData("USDBRL=X", Market.Fx)]
    [InlineData("GC=F", Market.Fx)]
    [InlineData("PETR4", Market.B3)]
    [InlineData("petr4.sa", Market.B3)]
    [InlineData("PETR4F", Market.B3)]
    [InlineData("B3SA3", Market.B3)]
    [InlineData("MXRF11", Market.B3)]
    [InlineData("^BVSP", Market.B3)]
    [InlineData("^IFIX", Market.B3)]
    [InlineData("IDIV", Market.B3)]
    [InlineData("AAPL", Market.Us)]
    [InlineData("^GSPC", Market.Us)]
    [InlineData("O", Market.Us)]
    public void TheSymbolTellsItsMarket(string symbol, Market market) => Assert.Equal(market, MarketSessions.MarketOf(symbol));

    [Theory]
    [InlineData("2026-12-16T09:59:59-03:00", false, "2026-12-16T10:00:00-03:00")]
    [InlineData("2026-12-16T10:00:00-03:00", true, "2026-12-16T18:20:00-03:00")]
    [InlineData("2026-12-16T18:10:00-03:00", true, "2026-12-16T18:20:00-03:00")]
    [InlineData("2026-12-16T18:20:00-03:00", false, "2026-12-17T10:00:00-03:00")]
    [InlineData("2026-12-16T18:30:00-03:00", false, "2026-12-17T10:00:00-03:00")]
    [InlineData("2026-12-18T19:00:00-03:00", false, "2026-12-21T10:00:00-03:00")] // over the weekend
    [InlineData("2026-12-25T11:00:00-03:00", false, "2026-12-28T10:00:00-03:00")] // a national holiday
    [InlineData("2026-12-31T11:00:00-03:00", false, "2027-01-04T10:00:00-03:00")] // banks open, the exchange does not
    public void TheExchangeIsOpenFromTheOpeningToTheToleranceAfterTheClose(string at, bool open, string next)
    {
        var state = Sessions().At(MarketSessions.MarketOf("PETR4"), At(at));
        Assert.Equal((open, At(next)), (state.Open, state.NextChangeAt!.Value));
    }

    [Fact]
    public void ADateClosedInTheSettingsHasNoSession()
    {
        _clock.Now = At("2026-12-16T11:00:00-03:00");
        var read = Sessions(null, ("session.b3.extraClosedDates", new object[] { "2026-12-16", "2026-12-17" }),
            ("session.us.closedDates", new object[] { "2026-12-16" })).Read()!;
        Assert.Equal((false, "2026-12-18T13:00:00.0000000Z"), (read.B3.Open, read.B3.NextChangeAt));
        Assert.Equal((false, "2026-12-17T14:30:00.0000000Z"), (read.Us.Open, read.Us.NextChangeAt));
        Assert.True(read.Fx.Open && read.Crypto.Open);
    }

    [Fact]
    public void TheHoursComeFromTheSettings()
    {
        var sessions = Sessions(null, ("session.b3.open", "09:00"), ("session.b3.close", "17:00"), ("session.b3.graceMinutes", 0m));
        Assert.True(sessions.At(Market.B3, At("2026-12-16T09:00:00-03:00")).Open);
        Assert.False(sessions.At(Market.B3, At("2026-12-16T17:00:00-03:00")).Open);
    }

    [Theory]
    [InlineData("2026-07-15T13:29:00Z", false)]
    [InlineData("2026-07-15T13:30:00Z", true)]
    [InlineData("2026-07-15T20:00:00Z", false)]
    [InlineData("2026-12-16T14:29:00Z", false)]
    [InlineData("2026-12-16T14:30:00Z", true)]
    [InlineData("2026-12-16T20:59:00Z", true)]
    [InlineData("2026-12-16T21:00:00Z", false)]
    [InlineData("2026-12-19T15:00:00Z", false)]
    public void NewYorkFollowsItsDaylightSaving(string at, bool open) =>
        Assert.Equal(open, Sessions().At(MarketSessions.MarketOf("AAPL"), At(at)).Open);

    [Fact]
    public void OnASundayOnlyTheCoinsAreOpen()
    {
        _clock.Now = At("2026-12-20T15:00:00Z");
        var read = Sessions().Read()!;
        Assert.Equal((false, false, false, true), (read.B3.Open, read.Us.Open, read.Fx.Open, read.Crypto.Open));
        Assert.Equal(("2026-12-21T00:00:00.0000000Z", null), (read.Fx.NextChangeAt, read.Crypto.NextChangeAt));
        Assert.Equal((true, At("2026-12-19T00:00:00Z")), (Sessions().At(Market.Fx, At("2026-12-18T23:59:30Z")).Open,
            Sessions().At(Market.Fx, At("2026-12-18T23:59:30Z")).NextChangeAt!.Value));
    }

    [Fact]
    public async Task TheCalendarOfTheExchangeWinsOverTheRuleAndIsNotReadAtEachQuestion()
    {
        // A day closed that no rule knows, and one that opens at 13h.
        var calendar = new Calendar(new(new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>>
        {
            [2026] = new Dictionary<DateOnly, TimeOnly?> { [new(2026, 12, 16)] = null, [new(2026, 12, 17)] = new(13, 0) }
        }));
        _clock.Now = At("2026-12-16T11:00:00-03:00");
        var sessions = Sessions(calendar);
        for (var i = 0; i < 100 && sessions.Read()!.B3.Open; i++) await Task.Delay(20);
        Assert.Equal((false, "2026-12-17T16:00:00.0000000Z"), (sessions.Read()!.B3.Open, sessions.Read()!.B3.NextChangeAt));
        Assert.Equal(1, calendar.Reads);
        _clock.Now += TimeSpan.FromHours(2);
        sessions.Read();
        for (var i = 0; i < 100 && calendar.Reads < 2; i++) await Task.Delay(20);
        Assert.Equal(2, calendar.Reads);
    }

    [Fact]
    public async Task ACalendarThatFailsLeavesTheRule()
    {
        _clock.Now = At("2026-12-16T11:00:00-03:00");
        var calendar = new Calendar(TradingSessions.Fallback) { Failure = new HttpRequestException() };
        var sessions = Sessions(calendar);
        sessions.Read();
        for (var i = 0; i < 100 && calendar.Reads == 0; i++) await Task.Delay(20);
        Assert.True(sessions.Read()!.B3.Open);
    }
}
