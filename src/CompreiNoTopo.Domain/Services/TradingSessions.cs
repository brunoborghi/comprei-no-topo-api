namespace CompreiNoTopo.Domain.Services;

/// <summary>One session of the exchange, in instants.</summary>
public sealed record TradingSession(DateOnly Date, DateTimeOffset Open, DateTimeOffset Close);

/// <summary>
/// Sessions of B3. A year of the calendar lists the weekdays that differ: null is a day without a session,
/// and a time is a late opening. A year that is not there falls back to the bank calendar, without the last
/// weekdays of December, when banks open and the exchange does not.
/// </summary>
public sealed class TradingSessions(IReadOnlyDictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>> years)
{
    private static readonly TimeZoneInfo Brasilia = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeOnly Opening = new(10, 0);

    public static TradingSessions Fallback { get; } = new(new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>>());

    public TradingSession? On(DateOnly day)
    {
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return null;
        var opening = Opening;
        if (years.TryGetValue(day.Year, out var listed))
        {
            if (listed.TryGetValue(day, out var late))
            {
                if (late is not { } time) return null;
                opening = time;
            }
        }
        else if (!FixedIncomeYieldEngine.IsBusinessDay(day) || (day.Month, day.Day) is (12, 24) or (12, 31)) return null;
        // The exchange follows New York: it closes one hour later while there is no daylight saving there.
        var closing = NewYork.IsDaylightSavingTime(day.ToDateTime(new(12, 0))) ? new TimeOnly(17, 0) : new TimeOnly(18, 0);
        return new(day, At(day, opening), At(day, closing));
    }

    public TradingSession Before(DateOnly day)
    {
        while (true)
            if (On(day = day.AddDays(-1)) is { } session) return session;
    }

    public TradingSession After(DateOnly day)
    {
        while (true)
            if (On(day = day.AddDays(1)) is { } session) return session;
    }

    /// <summary>The last session that has started.</summary>
    public TradingSession Latest(DateTimeOffset now) => On(DayOf(now)) is { } today && now >= today.Open ? today : Before(DayOf(now));

    public static DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Brasilia).DateTime);

    public static DateTimeOffset At(DateOnly day, TimeOnly time = default)
    {
        var local = day.ToDateTime(time);
        return new DateTimeOffset(local, Brasilia.GetUtcOffset(local)).ToUniversalTime();
    }
}
