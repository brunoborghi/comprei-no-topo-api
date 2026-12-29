using System.Globalization;

namespace CompreiNoTopo.Domain.Services;

/// <summary>Closing balance of one day with a position. Purchases less sales are the net flow; income is not.</summary>
public sealed record WealthDay(DateOnly Date, decimal BalanceBrl, decimal NetFlowBrl, bool Estimated, bool Adjusted)
{
    // Chained daily return since the last blocked month. Contributions do not move it.
    public decimal ReturnIndex { get; init; } = 1;
}

public sealed record WealthPeak(double BalanceBrl, string Date, bool Estimated);

/// <summary>Largest fall of the return index, in percent (zero or negative).</summary>
public sealed record MaxDrawdown(double Pct, string PeakDate, string TroughDate, bool Estimated, bool Partial);

public sealed record WealthIndicators(WealthPeak? Peak, MaxDrawdown? Drawdown, double? FromPeakPct)
{
    public static WealthIndicators From(DailyTwr daily)
    {
        if (daily.Days is not { Count: > 0 } days) return new(null, null, null);
        var top = days[0];
        foreach (var day in days)
            if (day.BalanceBrl > top.BalanceBrl) top = day;

        // Each blocked month starts another stretch. A fall never crosses one.
        var blocked = daily.Months.Where(m => m.Blockers.Count > 0).Select(m => m.Month).ToArray();
        WealthDay high = days[0], from = high, to = high;
        decimal worst = 0;
        var gaps = 0;
        foreach (var day in days)
        {
            var passed = blocked.Count(m => string.CompareOrdinal(m, Month(day)) < 0);
            if (passed != gaps || day.ReturnIndex > high.ReturnIndex) high = day;
            gaps = passed;
            if (high.ReturnIndex <= 0 || day.ReturnIndex / high.ReturnIndex - 1 is var fall && fall >= worst) continue;
            (worst, from, to) = (fall, high, day);
        }
        // Only the last month of the report holds the current balance.
        var current = daily.Months.LastOrDefault()?.Month == Month(days[^1]);
        return new(top.BalanceBrl > 0 ? new((double)top.BalanceBrl, Iso(top), top.Estimated) : null,
            new((double)worst * 100, Iso(from), Iso(to), from.Estimated || to.Estimated, blocked.Length > 0),
            current && top.BalanceBrl > 0 ? (double)(days[^1].BalanceBrl / top.BalanceBrl - 1) * 100 : null);
    }

    private static string Iso(WealthDay day) => day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Month(WealthDay day) => day.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
