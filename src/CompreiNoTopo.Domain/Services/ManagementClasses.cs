namespace CompreiNoTopo.Domain.Services;

/// One resolved month of an instrument. Idle marks a month without exposure, which no rate
/// counts. Start is empty when the month before could not be valued.
public sealed record ManagementRow(string Month, decimal? Start, decimal? Balance, decimal? Flow, decimal? Weighted,
    decimal? Income, decimal RatePct, bool Daily, string?[] Labels, string? Blocker, bool Idle = false);

/// Management-only cumulative return per asset class, from the resolved months of its
/// instruments, closed positions included. It never feeds the observed series or fiscal figures.
public static class ManagementClasses
{
    public static List<ManagementClass> Build(Dictionary<string, List<ManagementRow>> months,
        IReadOnlyDictionary<string, string> classes)
    {
        var result = new List<ManagementClass>();
        foreach (var group in months.Where(m => classes.ContainsKey(m.Key)).GroupBy(m => classes[m.Key])
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var estimates = new Dictionary<string, int>();
            var evidence = new Dictionary<string, int>();
            decimal? linked = null;
            string? from = null, blocker = null, blockerMonth = null;
            int counted = 0, blocked = 0;
            foreach (var month in group.SelectMany(m => m.Value).Where(r => !r.Idle).GroupBy(r => r.Month)
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var rows = month.ToList();
                var reason = rows.Select(r => r.Blocker).FirstOrDefault(b => b != null);
                decimal rate = 0;
                if (reason == null)
                {
                    // Sums first: a conversion inside the class leaves one member and enters
                    // another on the same day, so it cancels and is not a flow of the class.
                    decimal start = rows.Sum(r => r.Start!.Value), balance = rows.Sum(r => r.Balance!.Value),
                        flow = rows.Sum(r => r.Flow!.Value), weighted = rows.Sum(r => r.Weighted!.Value),
                        income = rows.Sum(r => r.Income!.Value);
                    var weight = rows.Sum(r => Math.Max(0, r.Start!.Value + r.Weighted!.Value));
                    if (rows.All(r => r.Daily) && weight > 0)
                        // Contracts accrue by the day. Their class is the average of what each earned.
                        rate = rows.Sum(r => r.RatePct * Math.Max(0, r.Start!.Value + r.Weighted!.Value)) / weight;
                    else
                    {
                        var basis = start == 0 && flow > 0 && balance > 0 ? flow : balance == 0 && start > 0 && flow < 0 ? start : start + weighted;
                        if (basis <= 0) reason = "nonpositive_base";
                        else
                        {
                            rate = (balance - start - flow + income) * 100m / basis;
                            if (rate <= -100m) reason = "invalid_rate";
                        }
                    }
                }
                if (reason != null)
                {
                    blocked++;
                    blocker ??= reason;
                    blockerMonth ??= month.Key;
                    continue;
                }
                linked = ((1 + (linked ?? 0) / 100m) * (1 + rate / 100m) - 1) * 100m;
                counted++;
                from ??= month.Key;
                foreach (var label in rows.SelectMany(r => r.Labels))
                {
                    var counts = ManagementScope.Documented(label) ? evidence : estimates;
                    counts[label!] = counts.GetValueOrDefault(label!) + 1;
                }
            }
            if (counted + blocked == 0) continue;
            result.Add(new(group.Key, linked, counted == 0 ? "unavailable" : blocked > 0 ? "partial" :
                estimates.Count > 0 ? "estimated" : "verified", from, counted, blocked, estimates, blocker, blockerMonth)
            { Evidence = evidence });
        }
        return result;
    }
}
