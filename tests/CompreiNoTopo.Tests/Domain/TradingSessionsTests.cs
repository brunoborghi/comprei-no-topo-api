using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class TradingSessionsTests
{
    private static readonly TradingSessions Listed = new(new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>>
    {
        [2026] = new Dictionary<DateOnly, TimeOnly?>
        {
            [new(2026, 1, 1)] = null,
            [new(2026, 2, 16)] = null,
            [new(2026, 2, 17)] = null,
            [new(2026, 2, 18)] = new(13, 0),
            [new(2026, 6, 4)] = null,
            [new(2026, 12, 24)] = null,
            [new(2026, 12, 25)] = null,
            [new(2026, 12, 31)] = null
        }
    });

    [Theory]
    [InlineData("2026-12-24")]
    [InlineData("2026-12-31")]
    [InlineData("2026-02-16")]
    [InlineData("2026-02-17")]
    [InlineData("2026-06-04")]
    [InlineData("2026-12-26")]
    public void ADayWithoutASessionIsTheSameWithTheCalendarAndWithoutIt(string day)
    {
        Assert.Null(Listed.On(DateOnly.Parse(day)));
        Assert.Null(TradingSessions.Fallback.On(DateOnly.Parse(day)));
    }

    [Theory]
    // New York without daylight saving: one hour later. The change there is on March 8 and November 1 of 2026.
    [InlineData("2026-12-30", "13:00", "21:00")]
    [InlineData("2026-03-06", "13:00", "21:00")]
    [InlineData("2026-03-09", "13:00", "20:00")]
    [InlineData("2026-10-30", "13:00", "20:00")]
    [InlineData("2026-11-03", "13:00", "21:00")]
    [InlineData("2026-02-18", "16:00", "21:00")]
    public void TheHoursFollowNewYorkAndTheLateOpening(string day, string open, string close)
    {
        var session = Listed.On(DateOnly.Parse(day))!;
        Assert.Equal((open, close), (session.Open.UtcDateTime.ToString("HH:mm"), session.Close.UtcDateTime.ToString("HH:mm")));
    }

    [Theory]
    [InlineData("2026-12-30T12:59:59Z", "2026-12-29")]
    [InlineData("2026-12-30T13:00:00Z", "2026-12-30")]
    // The evening of Brasília is already the next day in UTC.
    [InlineData("2026-12-31T01:00:00Z", "2026-12-30")]
    [InlineData("2026-12-31T15:00:00Z", "2026-12-30")]
    [InlineData("2026-02-18T14:00:00Z", "2026-02-13")]
    public void TheLatestSessionIsTheLastOneThatStarted(string now, string day) =>
        Assert.Equal(DateOnly.Parse(day), Listed.Latest(DateTimeOffset.Parse(now)).Date);

    [Fact]
    public void TheNextSessionCrossesTheYearIntoOneWithoutACalendar() =>
        Assert.Equal(new DateOnly(2027, 1, 4), Listed.After(new(2026, 12, 30)).Date);
}
