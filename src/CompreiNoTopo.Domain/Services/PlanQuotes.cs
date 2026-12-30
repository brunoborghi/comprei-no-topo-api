namespace CompreiNoTopo.Domain.Services;

// A pension plan publishes one closing quote per profile and month. A ticker is
// unitized only when the caller supplies its quotes. Everything else keeps the
// manual or curve valuation.
public static class PlanQuotes
{
    private static string Key(string? ticker) => ticker?.Trim().ToUpperInvariant() ?? "";

    public static bool Unitized(ConsolidationMarketContext? context, string? ticker)
    {
        var key = Key(ticker);
        return key != "" && context?.PlanQuotes?.Keys.Any(k => k.Symbol == key) == true;
    }

    public static decimal? On(ConsolidationMarketContext? context, string? ticker, DateOnly day) =>
        context?.PlanQuotes?.TryGetValue((Key(ticker), day), out var quote) == true && quote > 0 ? quote : null;

    // Latest published quote inside [from, through].
    public static (DateOnly Day, decimal Quote)? Latest(ConsolidationMarketContext? context, string? ticker,
        DateOnly through, DateOnly? from = null)
    {
        var key = Key(ticker);
        (DateOnly Day, decimal Quote)? best = null;
        foreach (var (id, quote) in context?.PlanQuotes ?? new Dictionary<(string Symbol, DateOnly Day), decimal>())
            if (id.Symbol == key && quote > 0 && id.Day <= through && (from == null || id.Day >= from) &&
                (best == null || id.Day > best.Value.Day)) best = (id.Day, quote);
        return best;
    }

    // A profile switch keeps the money and changes how many units it is, so the quote moves the
    // other way. Units after over units before, across every such row: the quote ratio times
    // this is a return again.
    public static decimal UnitScale(IEnumerable<Entities.PortfolioTransaction> rows)
    {
        decimal units = 0, scale = 1;
        foreach (var t in rows.Where(t => t.Status is not ("Cancelado" or "Cancelada"))
            .OrderBy(t => t.Date, StringComparer.Ordinal).ThenBy(t => PortfolioConsolidationEngine.GetSameDaySortRank(t.Type)))
        {
            var quantity = Math.Abs((decimal)(t.Quantity ?? 0));
            var factor = (decimal)(t.EventFactor ?? 0);
            var next = t.Type switch
            {
                "Compra" or "Aporte" => units + quantity,
                "Venda" or "Retirada" => Math.Max(0, units - quantity),
                "Desdobramento" => factor > 0 ? units * factor : units + quantity,
                "Grupamento" => factor > 0 ? units * (factor > 1 ? 1 / factor : factor) : units - quantity,
                _ => units
            };
            if (t.Type is "Desdobramento" or "Grupamento" && units > 0 && next > 0) scale *= next / units;
            units = next;
        }
        return scale;
    }

    // Contributions whose month has no published quote yet. They count at face value.
    public static bool Pending(Entities.PortfolioTransaction t) =>
        t.Type is "Compra" or "Aporte" && t.Group != "Conversão" && t.Quantity is not > 0;
}
