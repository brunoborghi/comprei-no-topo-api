using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// Pending holds, for each matched event, the date the ledger applied it and the market factor.
/// Later holds events that happened with no position after an earlier holding period: the
/// adjusted closes of that period already carry their factors and the ledger never posts them.
/// Missing holds the dates of market events of the holding period that the ledger did not post.
public sealed record SplitPlan(bool Reconciled, IReadOnlyList<(DateOnly Applied, decimal Factor)> Pending,
    IReadOnlyList<(DateOnly Applied, decimal Factor)>? Later = null, IReadOnlyList<DateOnly>? Missing = null);

/// Matches market quantity events with the ledger. Split-adjusted closes are only comparable
/// with ledger quantities when every event of the holding period is known on both sides.
public static class SplitReconciliation
{
    /// Rows belong to one ticker, carry a valid date and follow the order of the return series.
    public static SplitPlan Resolve(IReadOnlyList<PortfolioTransaction> rows,
        IReadOnlyList<HistoricalSplitEvent>? market, DateOnly end, DateOnly? coveredFrom = null)
    {
        decimal quantity = 0;
        var steps = new List<(DateOnly Date, decimal After)>();
        var ledger = new List<(DateOnly Date, decimal Factor)>();
        foreach (var t in rows)
        {
            var date = DateOnly.ParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var qty = Math.Abs((decimal)(t.Quantity ?? 0));
            var before = quantity;
            if (t.Type is "Compra" or "Aporte") quantity += qty;
            else if (t.Type is "Venda" or "Retirada") quantity -= qty;
            else if (t.Type == "Grupamento")
                quantity = t.EventFactor is > 0
                    ? quantity * (decimal)(t.EventFactor > 1 ? 1 / t.EventFactor.Value : t.EventFactor.Value)
                    : quantity - qty;
            else if (t.Type is "Desdobramento" or "Bonificação" or "Bonificacao")
                quantity = t.EventFactor is > 0 ? quantity * (decimal)t.EventFactor.Value : quantity + qty;
            else continue;
            steps.Add((date, quantity));
            if (t.Type is "Desdobramento" or "Grupamento" or "Bonificação" or "Bonificacao" && before > 0)
                ledger.Add((date, quantity / before));
        }

        // An event outside the holding period does not change a quantity the ledger knows.
        var known = (market ?? []).Where(e => e.ExDate <= end && e.Factor > 0 && double.IsFinite(e.Factor))
            .DistinctBy(e => (e.ExDate, e.Factor)).OrderBy(e => e.ExDate).ToList();
        var relevant = known.Where(e => steps.LastOrDefault(s => s.Date < e.ExDate).After > 0).ToList();
        var later = known.Where(e => steps.LastOrDefault(s => s.Date < e.ExDate).After <= 0 &&
            steps.Any(s => s.Date < e.ExDate && s.After > 0)).Select(e => (e.ExDate, (decimal)e.Factor)).ToList();
        var free = ledger.OrderBy(e => e.Date).ToList();
        var pending = new List<(DateOnly Applied, decimal Factor)>();
        var matched = true;
        var missing = new List<DateOnly>();
        foreach (var e in relevant)
        {
            var factor = (decimal)e.Factor;
            // A bonus share is credited weeks after the ex-date and rounds fractions down.
            var index = free.FindIndex(l => l.Date >= e.ExDate.AddDays(-7) && l.Date <= e.ExDate.AddDays(60) &&
                Math.Abs(l.Factor / factor - 1) <= 0.02m);
            if (index < 0) { matched = false; missing.Add(e.ExDate); continue; }
            pending.Add((free[index].Date, factor));
            free.RemoveAt(index);
        }
        // The feed cannot confirm an event older than its range. The adjusted closes carry it
        // all the same, so the ledger entry stands with its own factor.
        if (coveredFrom is { } from)
        {
            pending.AddRange(free.Where(l => l.Date < from).Select(l => (l.Date, l.Factor)));
            free.RemoveAll(l => l.Date < from);
        }
        return new(matched && free.Count == 0, pending.OrderBy(p => p.Applied).ToList(), later, missing);
    }
}
