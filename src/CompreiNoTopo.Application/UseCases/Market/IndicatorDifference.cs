namespace CompreiNoTopo.Application.UseCases.Market;

/// How far apart two sources are about one indicator, both in the units of the API.
public static class IndicatorDifference
{
    public const double LimitPct = 5;

    // The sources round to the cent. Below it there is nothing to compare.
    private const double Rounding = .01 + 1e-9;

    /// In percent of the larger of the two, so that the order does not matter and zero is not a special case.
    public static double Percent(double a, double b)
    {
        var apart = Math.Abs(a - b);
        return apart <= Rounding ? 0 : 100 * apart / Math.Max(Math.Abs(a), Math.Abs(b));
    }
}
