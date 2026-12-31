using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Infrastructure.Market;

public enum Market { B3, Us, Fx, Crypto }

/// OpenedAt is null while it is closed. NextChangeAt is null for a market that never closes.
public sealed record MarketState(bool Open, DateTimeOffset? OpenedAt, DateTimeOffset? NextChangeAt);

/// Which market is open and when that changes. The hours are of the settings; the holidays of B3 are of its calendar.
public sealed partial class MarketSessions(ISettings settings, TimeProvider clock, ITradingCalendar? calendar = null) : IMarketSessions
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    // The reader keeps each year for days. This only notices a new year, or a calendar that failed before.
    private static readonly TimeSpan CalendarAge = TimeSpan.FromHours(1);
    // More than the closed dates the settings accept, with the weekends between them.
    private const int DaysAhead = 90;

    private readonly Lock _turn = new();
    private volatile TradingSessions _days = TradingSessions.Fallback;
    private DateTimeOffset _due = DateTimeOffset.MinValue;

    [GeneratedRegex(@"^[A-Z]{4}\d{1,2}\z", RegexOptions.None, 1000)]
    private static partial Regex Listed();

    public static Market MarketOf(string symbol)
    {
        var clean = symbol.Trim().ToUpperInvariant();
        if (clean.EndsWith("-USD", StringComparison.Ordinal)) return Market.Crypto;
        if (clean.Contains("=X", StringComparison.Ordinal) || clean.EndsWith("=F", StringComparison.Ordinal)) return Market.Fx;
        return clean.EndsWith(".SA", StringComparison.Ordinal) || MarketProxyService.IsB3Symbol(BrapiSymbols.Canonical(clean)) ||
            Listed().IsMatch(clean) ? Market.B3 : Market.Us;
    }

    public MarketSessionsView? Read()
    {
        var now = clock.GetUtcNow();
        MarketSession Of(Market market)
        {
            var state = At(market, now);
            return new(state.Open, state.NextChangeAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }
        return new(Of(Market.B3), Of(Market.Us), Of(Market.Fx), Of(Market.Crypto));
    }

    public MarketState At(Market market, DateTimeOffset instant)
    {
        if (market == Market.Crypto) return new(true, null, null);
        var hours = market switch { Market.B3 => B3(), Market.Us => Us(), _ => Fx };
        // The tolerance may take a session past midnight.
        var day = DateOnly.FromDateTime(instant.UtcDateTime).AddDays(-2);
        for (var i = 0; i < DaysAhead; i++)
            if (hours(day.AddDays(i)) is { } session && instant < session.Close)
                return instant >= session.Open ? new(true, session.Open, session.Close) : new(false, null, session.Open);
        return new(false, null, null);
    }

    private static bool Weekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    private static string Text(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static TimeOnly Time(string text) => TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture);

    private Func<DateOnly, (DateTimeOffset Open, DateTimeOffset Close)?> B3()
    {
        var view = settings.Current;
        var (open, close) = (Time(view.Text("session.b3.open")), Time(view.Text("session.b3.close")));
        var grace = TimeSpan.FromMinutes(view.Int("session.b3.graceMinutes"));
        var closed = view.List("session.b3.extraClosedDates");
        var days = Days();
        return day =>
        {
            if (days.On(day) is not { } session || closed.Contains(Text(day))) return null;
            var opening = TradingSessions.At(day, open);
            // Only a day that opens late, as Ash Wednesday, has another opening in the calendar.
            if (session.Open > TradingSessions.At(day, new(10, 0)) && session.Open > opening) opening = session.Open;
            return (opening, TradingSessions.At(day, close) + grace);
        };
    }

    private Func<DateOnly, (DateTimeOffset Open, DateTimeOffset Close)?> Us()
    {
        var view = settings.Current;
        var (open, close) = (Time(view.Text("session.us.open")), Time(view.Text("session.us.close")));
        var closed = view.List("session.us.closedDates");
        static DateTimeOffset There(DateOnly day, TimeOnly time)
        {
            var local = day.ToDateTime(time);
            return new(local, NewYork.GetUtcOffset(local));
        }
        return day => Weekend(day) || closed.Contains(Text(day)) ? null : (There(day, open), There(day, close));
    }

    private static (DateTimeOffset Open, DateTimeOffset Close)? Fx(DateOnly day)
    {
        if (Weekend(day)) return null;
        var monday = day.AddDays(-((int)day.DayOfWeek - 1)).ToDateTime(default);
        return (new(monday, TimeSpan.Zero), new(monday.AddDays(5), TimeSpan.Zero));
    }

    /// The session of B3 before a day.
    public DateOnly Before(DateOnly day) => Days().Before(day).Date;

    /// The calendar known now. It is read behind the question, which never waits: until then the rule of the domain is used.
    private TradingSessions Days()
    {
        if (calendar is null) return _days;
        var now = clock.GetUtcNow();
        lock (_turn)
        {
            if (now < _due) return _days;
            _due = now + CalendarAge;
        }
        _ = Task.Run(async () =>
        {
            try { _days = await calendar.ReadAsync(TradingSessions.DayOf(now), CancellationToken.None); }
            catch (Exception)
            {
                // The one known before stays, and it is asked again in an hour.
            }
        });
        return _days;
    }
}
