using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Reads a statement and compares it with the owner's ledger. Writes nothing.
public sealed class PreviewStatementHandler(IPortfolioReader reader, IStatementReader statements, StatementSources sources)
{
    public async Task<StatementPreview> ExecuteAsync(string uid, Stream pdf, string? source, CancellationToken ct,
        bool migrate = false) =>
        Compare(statements, sources, pdf, source, (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid), migrate);

    internal static DateOnly Day(StatementQuote quote) =>
        DateOnly.ParseExact(quote.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static StatementPreview Compare(IStatementReader statements, StatementSources sources, Stream pdf,
        string? source, PortfolioSnapshot basis, bool migrate = false)
    {
        IReadOnlyList<StatementWord> words;
        try { words = statements.Words(pdf); }
        // Not a readable PDF. Say nothing about its content.
        catch (Exception e) when (e is not OperationCanceledException) { words = []; }
        var (plan, statement) = sources.Read(source, words);
        var preview = PlanStatementImport.Build(plan, statement, basis.Transactions, migrate);
        // A published quote never changes. A different stored value needs a person to look.
        var stored = basis.PlanQuotes.ToLookup(q => (q.Ticker, q.Day), q => q.Quote);
        var changed = preview.Quotes.Where(q => stored[(q.Ticker, Day(q))].Any(old => old != q.Quote))
            .Select(q => new StatementIssue(q.Day[..7], "quote_conflict", $"{q.Ticker}: cota já gravada com outro valor.")).ToList();
        return changed.Count == 0 ? preview : preview with { Writable = false, Issues = [.. preview.Issues, .. changed] };
    }
}
