using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// Pending holds, for each matched event, the date the ledger applied it and the market factor.
public sealed record SplitPlan(bool Reconciled, IReadOnlyList<(DateOnly Applied, decimal Factor)> Pending);

/// Matches market quantity events with the ledger. Split-adjusted closes are only comparable
/// with ledger quantities when every event of the holding period is known on both sides.
public static class SplitReconciliation
{
    /// Rows belong to one ticker, carry a valid date and follow the order of the return series.
    public static SplitPlan Resolve(IReadOnlyList<PortfolioTransaction> rows,
        IReadOnlyList<HistoricalSplitEvent>? market, DateOnly end)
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
        var relevant = (market ?? []).Where(e => e.ExDate <= end && e.Factor > 0 && double.IsFinite(e.Factor))
            .Where(e => steps.LastOrDefault(s => s.Date < e.ExDate).After > 0)
            .OrderBy(e => e.ExDate).ToList();
        var free = ledger.OrderBy(e => e.Date).ToList();
        var pending = new List<(DateOnly Applied, decimal Factor)>();
        var matched = true;
        foreach (var e in relevant)
        {
            var factor = (decimal)e.Factor;
            // A bonus share is credited weeks after the ex-date and rounds fractions down.
            var index = free.FindIndex(l => l.Date >= e.ExDate.AddDays(-7) && l.Date <= e.ExDate.AddDays(60) &&
                Math.Abs(l.Factor / factor - 1) <= 0.02m);
            if (index < 0) { matched = false; continue; }
            pending.Add((free[index].Date, factor));
            free.RemoveAt(index);
        }
        return new(matched && free.Count == 0, pending);
    }
}
