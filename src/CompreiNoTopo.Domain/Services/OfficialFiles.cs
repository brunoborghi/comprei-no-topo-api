namespace CompreiNoTopo.Domain.Services;

/// <summary>
/// The yearly files of B3 and CVM around the turn of the year. Every day here is of Brasília: a year has
/// not begun for the exchange while its first session has not, whatever the calendar says.
/// </summary>
public static class OfficialFiles
{
    /// <summary>
    /// The years a collection reads when nobody says which. In January the year before comes too: its last
    /// sessions, and the December report of the funds, are only in its own files.
    /// </summary>
    public static int[] Years(DateOnly today) => today.Month == 1 ? [today.Year - 1, today.Year] : [today.Year];

    public static DateOnly FirstSession(int year, TradingSessions sessions) => sessions.After(new DateOnly(year - 1, 12, 31)).Date;

    /// <summary>The file of a year is published after its first session, and is owed from the day after it.</summary>
    public static bool PricesDue(int year, DateOnly today, TradingSessions sessions) =>
        year < today.Year || year == today.Year && FirstSession(year, sessions) < today;

    /// <summary>
    /// The January report may be delivered until the middle of February, and CVM renews its files once a week.
    /// </summary>
    public static bool FundReportsDue(int year, DateOnly today) => today >= new DateOnly(year, 3, 1);

    /// <summary>How many months of the year are over.</summary>
    public static int ClosedMonths(int year, DateOnly today) => year < today.Year ? 12 : year == today.Year ? today.Month - 1 : 0;
}
