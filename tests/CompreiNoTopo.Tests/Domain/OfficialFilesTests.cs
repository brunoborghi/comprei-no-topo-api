using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class OfficialFilesTests
{
    private static DateOnly Day(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd");

    [Theory]
    // The run of 31/12 at 21h in Brasília, when UTC is in the next year.
    [InlineData("2027-01-01T00:00:00Z", "2026")]
    [InlineData("2027-01-01T15:00:00Z", "2026,2027")]
    [InlineData("2027-02-01T00:00:00Z", "2026,2027")]
    [InlineData("2027-02-01T15:00:00Z", "2027")]
    public void InJanuaryTheYearBeforeIsStillCollected(string now, string years) =>
        Assert.Equal(years, string.Join(',', OfficialFiles.Years(TradingSessions.DayOf(DateTimeOffset.Parse(now)))));

    [Theory]
    [InlineData("2026-12-31", false)]
    [InlineData("2027-01-01", false)] // holiday
    [InlineData("2027-01-02", false)] // Saturday
    [InlineData("2027-01-03", false)]
    [InlineData("2027-01-04", false)] // first session: the file comes after it
    [InlineData("2027-01-05", true)]
    [InlineData("2028-01-01", true)]
    public void TheFileOfTheYearIsOwedFromTheDayAfterItsFirstSession(string today, bool due)
    {
        Assert.Equal(Day("2027-01-04"), OfficialFiles.FirstSession(2027, TradingSessions.Fallback));
        Assert.Equal(due, OfficialFiles.PricesDue(2027, Day(today), TradingSessions.Fallback));
        Assert.True(OfficialFiles.PricesDue(2025, Day(today), TradingSessions.Fallback));
    }

    [Fact]
    public void TheCalendarOfTheExchangeMovesTheFirstSession()
    {
        var sessions = new TradingSessions(new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>>
        {
            [2027] = new Dictionary<DateOnly, TimeOnly?> { [Day("2027-01-01")] = null, [Day("2027-01-04")] = null }
        });
        Assert.False(OfficialFiles.PricesDue(2027, Day("2027-01-05"), sessions));
        Assert.True(OfficialFiles.PricesDue(2027, Day("2027-01-06"), sessions));
    }

    [Theory]
    [InlineData(2027, "2027-01-15", false)]
    [InlineData(2027, "2027-02-28", false)]
    [InlineData(2027, "2027-03-01", true)]
    [InlineData(2026, "2027-01-01", true)]
    public void TheReportsOfTheFundsAreOwedFromMarch(int year, string today, bool due) =>
        Assert.Equal(due, OfficialFiles.FundReportsDue(year, Day(today)));

    [Theory]
    [InlineData(2026, "2027-01-01", 12)]
    [InlineData(2027, "2026-12-31", 0)]
    [InlineData(2027, "2027-01-31", 0)]
    [InlineData(2027, "2027-03-02", 2)]
    public void OnlyTheMonthsThatAreOverAreExpected(int year, string today, int months) =>
        Assert.Equal(months, OfficialFiles.ClosedMonths(year, Day(today)));
}
