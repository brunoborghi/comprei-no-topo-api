using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record ComparableMonth(string Month, decimal? SubsetReturnPct, int Included, int Excluded,
    int Estimated, Dictionary<string, int> ExclusionReasons);

public sealed record ManagementComparison(string Revision, List<ComparableMonth> Months)
{
    public bool ManagementOnly => true;

    // Reuse the report selected by the authorized reader. Membership may change every month.
    public static PortfolioSnapshot Attach(PortfolioSnapshot snapshot)
    {
        if (snapshot.ConsolidatedSummary?.Returns is not { Method: "modified_dietz_monthly", QualityVersion: >= 1 } report ||
            string.IsNullOrWhiteSpace(report.Revision)) return snapshot;
        var comparison = Build(report);
        return comparison.Months.Count == 0 ? snapshot : snapshot with { ManagementComparison = comparison };
    }

    public static ManagementComparison Build(ReturnReport report)
    {
        var months = new List<ComparableMonth>();
        var inputs = report.Instruments.SelectMany(s => s.Points.Select((point, i) =>
            (point, s.Key, estimatedOpening: i > 0 && s.Points[i - 1].Input.Estimate != null)))
            .ToLookup(entry => entry.point.Input.Month);
        foreach (var total in report.Portfolio.Points.Where(p => p.ReturnPct == null))
        {
            var exclusions = new Dictionary<string, int>();
            decimal result = 0, basis = 0;
            int included = 0, estimated = 0;
            foreach (var (point, key, estimatedOpening) in inputs[total.Input.Month])
            {
                if (string.Equals(key, "RDB", StringComparison.OrdinalIgnoreCase) ||
                    key?.StartsWith("RDB-", StringComparison.OrdinalIgnoreCase) == true)
                {
                    exclusions["rdb_deferred"] = exclusions.GetValueOrDefault("rdb_deferred") + 1;
                    continue;
                }
                // Opening balance is the exact inverse of the observed change, including new positions.
                var weight = point.Input.Balance - point.ChangeBrl + point.Input.WeightedFlow;
                if (point.Gap != null || point.ReturnPct == null || weight is not > 0 || point.ResultBrl == null)
                {
                    var reason = point.Gap ?? "unavailable";
                    exclusions[reason] = exclusions.GetValueOrDefault(reason) + 1;
                    continue;
                }
                basis += weight.Value;
                result += point.ResultBrl.Value;
                included++;
                if (estimatedOpening || point.Input.Estimate != null) estimated++;
            }
            months.Add(new(total.Input.Month, basis > 0 ? result / basis * 100m : null, included,
                exclusions.Values.Sum(), estimated, exclusions));
        }
        return new(report.Revision, months);
    }
}
