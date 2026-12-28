namespace CompreiNoTopo.Domain.Services;

/// Tells whether a monthly close series is restated by quantity events. The exchange file
/// publishes the traded price and the market feed divides it by every later factor, so the
/// series itself is the evidence: around an event a traded price moves by the factor.
public static class CloseBasis
{
    public const string Raw = "raw", Adjusted = "adjusted", Unknown = "unknown";

    /// A factor near one cannot be told apart from an ordinary monthly move.
    private const double Testable = 0.51;

    public static string Resolve(IReadOnlyDictionary<string, double>? closes,
        IEnumerable<(DateOnly Date, double Factor)> events, bool brazilian)
    {
        int raw = 0, adjusted = 0;
        foreach (var (date, factor) in events)
        {
            if (closes == null || !(factor > 0) || !double.IsFinite(factor)) continue;
            var size = Math.Log(factor);
            var month = new DateOnly(date.Year, date.Month, 1);
            if (Math.Abs(size) < Testable ||
                !closes.TryGetValue(month.AddMonths(-1).ToString("yyyy-MM"), out var before) || !(before > 0) ||
                !closes.TryGetValue(month.ToString("yyyy-MM"), out var after) || !(after > 0)) continue;
            var move = Math.Log(before / after);
            var limit = 0.35 * Math.Abs(size);
            if (Math.Abs(move - size) < limit) raw++;
            else if (Math.Abs(move) < limit) adjusted++;
        }
        return raw > 0 && adjusted > 0 ? Unknown : raw > 0 ? Raw : adjusted > 0 ? Adjusted : brazilian ? Raw : Adjusted;
    }
}
