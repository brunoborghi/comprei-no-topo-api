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

    // Contributions whose month has no published quote yet. They count at face value.
    public static bool Pending(Entities.PortfolioTransaction t) =>
        t.Type is "Compra" or "Aporte" && t.Group != "Conversão" && t.Quantity is not > 0;
}
