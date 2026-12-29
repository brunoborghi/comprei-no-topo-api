using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public static class PlanQuoteBook
{
    // Plan quotes only apply to a ticker whose ledger is kept in plan units.
    // Rows entered in reais, before the statement import, keep the old valuation.
    public static IReadOnlyDictionary<(string Symbol, DateOnly Day), decimal>? Accept(
        IEnumerable<PortfolioTransaction> transactions, IReadOnlyDictionary<(string Symbol, DateOnly Day), decimal> quotes)
    {
        if (quotes.Count == 0) return null;
        var rejected = new HashSet<string>();
        foreach (var t in transactions)
        {
            var key = t.Ticker?.Trim().ToUpperInvariant();
            if (key == null || t.Status is "Cancelado" or "Cancelada" || t.Group == "Conversão" ||
                t.Type is not ("Compra" or "Aporte" or "Venda" or "Retirada") || t.Quantity is not > 0) continue;
            if (!DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                !quotes.TryGetValue((key, day), out var quote) || t.UnitPrice is not { } price ||
                Math.Abs((decimal)price - quote) > 0.00005m) rejected.Add(key);
        }
        var accepted = quotes.Where(q => !rejected.Contains(q.Key.Symbol)).ToDictionary();
        return accepted.Count == 0 ? null : accepted;
    }

    // A ticker whose rows are in plan units is valued by its quotes. A row in reais next to them
    // would send the whole ticker back to the old valuation, so only rows at a stored quote enter.
    // The statement route is the one that writes anything else there. A ticker that only has
    // quotes left, after a migration was undone, is in reais again and takes any row.
    public static string? Refused(PortfolioSnapshot book, IEnumerable<PortfolioTransaction> rows)
    {
        if (book.PlanQuotes.Count == 0) return null;
        var quotes = book.PlanQuotes.ToLookup(q => q.Ticker.Trim().ToUpperInvariant());
        var valued = Accept(book.Transactions, book.PlanQuotes.GroupBy(q => (q.Ticker.Trim().ToUpperInvariant(), q.Day))
            .ToDictionary(g => g.Key, g => g.First().Quote))?.Keys.Select(k => k.Symbol).ToHashSet() ?? [];
        var kept = book.Transactions.Where(t => t.Status is not ("Cancelado" or "Cancelada") && t.Quantity is > 0)
            .Select(t => t.Ticker?.Trim().ToUpperInvariant()).Where(k => k != null && valued.Contains(k)).ToHashSet();
        foreach (var t in rows)
        {
            var key = t.Ticker?.Trim().ToUpperInvariant();
            if (key == null || !kept.Contains(key) || t.Status is "Cancelado" or "Cancelada") continue;
            if (t.Quantity is > 0 && t.UnitPrice is { } price &&
                DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
                quotes[key].Any(q => q.Day == day && Math.Abs((decimal)price - q.Quote) <= 0.00005m)) continue;
            return key;
        }
        return null;
    }

    // Every recalculation of a book must pass through here, or a ledger kept in
    // plan units is valued by the contract curve. The context stays null when
    // the caller had none and the book has no usable quote.
    public static ConsolidationMarketContext? Attach(PortfolioSnapshot book,
        IEnumerable<PortfolioTransaction> transactions, ConsolidationMarketContext? context) =>
        Contracts(book, Quotes(book, transactions, context));

    // Contracts travel with the book: a position without a curve of its own takes the product's.
    // They never create a context. A caller that recalculates without market data keeps doing so.
    private static ConsolidationMarketContext? Contracts(PortfolioSnapshot book, ConsolidationMarketContext? context)
    {
        if (context == null) return null;
        var products = book.CustomProducts.Where(p => p.OwnerId == book.OwnerId).ToList();
        return products.Count == 0 ? context : context with { Products = products };
    }

    private static ConsolidationMarketContext? Quotes(PortfolioSnapshot book,
        IEnumerable<PortfolioTransaction> transactions, ConsolidationMarketContext? context)
    {
        if (book.PlanQuotes.Count == 0) return context;
        var stored = new Dictionary<(string Symbol, DateOnly Day), decimal>();
        foreach (var quote in book.PlanQuotes)
            if (quote.OwnerId != book.OwnerId || quote.Quote <= 0 ||
                !stored.TryAdd((quote.Ticker.Trim().ToUpperInvariant(), quote.Day), quote.Quote))
                throw new PortfolioConflictException("Cotas do plano inconsistentes.");
        return Accept(transactions, stored) is { } accepted
            ? (context ?? new ConsolidationMarketContext()) with { PlanQuotes = accepted } : context;
    }
}
