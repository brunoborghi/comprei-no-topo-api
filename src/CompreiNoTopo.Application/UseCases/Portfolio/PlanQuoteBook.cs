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
