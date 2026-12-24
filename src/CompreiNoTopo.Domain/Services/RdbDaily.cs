namespace CompreiNoTopo.Domain.Services;

/// <summary>Gross daily scenario for a single RDB at one contracted percentage of CDI.</summary>
public static class RdbDaily
{
    // Both inputs use percentage points, e.g. 0.05 daily CDI and 120 percent participation.
    // Caller supplies the applicable accrual rate, distinguishes missing data from holidays
    // and propagates belowZero as a reconciliation issue. Do not round between days.
    public static decimal Close(decimal previous, decimal purchases, decimal sales,
        decimal cdiPct, decimal ratePct, out bool belowZero)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(previous);
        ArgumentOutOfRangeException.ThrowIfNegative(purchases);
        ArgumentOutOfRangeException.ThrowIfNegative(sales);
        ArgumentOutOfRangeException.ThrowIfNegative(ratePct);
        var factor = 1m + cdiPct * ratePct / 10_000m;
        ArgumentOutOfRangeException.ThrowIfNegative(factor, nameof(cdiPct));
        var balance = previous * factor + purchases - sales;
        belowZero = balance < 0m;
        return Math.Max(0m, balance);
    }
}
