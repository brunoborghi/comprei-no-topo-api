using System.Globalization;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public static class HistoricalSplits
{
    /// The splits and bonus shares among the collected events. The same event read twice would be applied twice.
    public static List<HistoricalSplitEvent> Read(IEnumerable<ServerCorporateEvent> events)
    {
        var splits = new List<HistoricalSplitEvent>();
        foreach (var ev in events)
        {
            if (!ev.Kind.Equals("split", StringComparison.OrdinalIgnoreCase) && !ev.Kind.Equals("bonus", StringComparison.OrdinalIgnoreCase) ||
                ev.Numerator is not > 0 || ev.Denominator is not > 0 ||
                !DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate)) continue;
            var factor = ev.Numerator.Value / ev.Denominator.Value;
            if (factor > 0 && Math.Abs(factor - 1.0) > 0.005 &&
                !splits.Any(x => x.ExDate == exDate && Math.Abs(x.Factor - factor) < 1e-9))
                splits.Add(new(exDate, factor));
        }
        return splits;
    }
}
