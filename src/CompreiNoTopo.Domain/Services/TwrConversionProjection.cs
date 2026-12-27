using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

// Only used by DailyTwr. A filtered report must never project half a conversion.
public sealed class TwrConversionProjection
{
    private readonly Dictionary<string, PortfolioTransaction> legs;

    public TwrConversionProjection(IEnumerable<PortfolioTransaction> validatedLegs)
        => legs = validatedLegs.ToDictionary(t => t.ExternalId!, StringComparer.Ordinal);

    public IReadOnlyList<PortfolioTransaction> Project(IReadOnlyList<PortfolioTransaction> rows)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.ExternalId is not { } id || !legs.TryGetValue(id, out var expected)) continue;
            if (row != expected || !matched.Add(id)) return rows;
        }
        if (matched.Count == 0 || matched.Count != legs.Count) return rows;
        return rows.Select(t => t.ExternalId is { } id && matched.Contains(id)
            ? t with { Group = "Conversão" } : t).ToArray();
    }
}
