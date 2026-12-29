using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// What may be corrected or removed by hand, one row at a time. The same rules serve both commands.
internal static class TransactionChange
{
    // Why the row is not the holder's to change. Null when it is.
    public static (string Reason, string Message)? Locked(PortfolioTransaction row, StatementSources? sources)
    {
        if (!string.IsNullOrWhiteSpace(row.ExternalId))
        {
            if (sources?.Wrote(row.ExternalId.Trim()) != true)
                return ("imported", "Lançamento importado de um arquivo. Corrija na origem.");
            return row.ExternalId.Trim().EndsWith(PlanStatementImport.PendingSuffix, StringComparison.Ordinal)
                ? ("plan_pending", "Contribuição aguardando a cota do plano. O próximo extrato a substitui.")
                : ("plan_statement", "Lançamento do extrato do plano. Use o extrato para corrigir.");
        }
        return row.Group == "Conversão"
            ? ("conversion", "Lançamento de uma conversão. As duas pontas mudam juntas.") : null;
    }

    // A null edited row is a removal.
    public static void Require(PortfolioSnapshot book, PortfolioTransaction original, PortfolioTransaction? edited, StatementSources? sources)
    {
        if (Locked(original, sources) is { } locked)
            throw new TransactionRefusedException("transaction_locked", locked.Message, locked.Reason);
        var after = Apply(book.Transactions, original, edited);
        if (edited != null)
        {
            if (original.Type != "Compra" && AddTransactionUseCase.MissingProduct(book, edited))
                throw new TransactionRefusedException("product_missing", "Produto personalizado ausente ou divergente.");
            // Against the book as it is: the row itself is what may keep the ticker in units.
            if (PlanQuoteBook.Refused(book, [edited]) is { } unitized)
                throw new TransactionRefusedException("plan_units", $"{unitized} é mantido em cotas. Use a data e o valor de uma cota do plano.");
        }
        var unmatched = Unmatched(book);
        if (Unmatched(book with { Transactions = after }).Any(id => id == original.Id || !unmatched.Contains(id)))
            throw new TransactionRefusedException("amortization_unmatched", AmortizationRule.Message);
        var open = LedgerConsistency.OpenConversions(book.Transactions);
        if (LedgerConsistency.OpenConversions(after).Any(id => !open.Contains(id)))
            throw new TransactionRefusedException("conversion_broken", "A alteração desfaz uma conversão registrada na carteira.");
        var uncovered = LedgerConsistency.Uncovered(book.Transactions);
        if (LedgerConsistency.Uncovered(after).Any(x => x.Value > uncovered.GetValueOrDefault(x.Key) + 1e-8))
            throw new TransactionRefusedException("position_oversold", "A alteração deixaria uma venda maior do que a posição na data.");
    }

    // The row keeps its place, so the calculation sees the order it will read back.
    public static List<PortfolioTransaction> Apply(IEnumerable<PortfolioTransaction> rows, PortfolioTransaction original, PortfolioTransaction? edited) =>
        rows.Where(t => edited != null || t.Id != original.Id).Select(t => t.Id == original.Id ? edited! : t).ToList();

    private static HashSet<string> Unmatched(PortfolioSnapshot book) => book.Transactions
        .Where(t => t.Type == FixedIncomeYieldEngine.Amortization && t.Status is not ("Cancelado" or "Cancelada") &&
            AmortizationRule.Refused(book, [t]) != null)
        .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
}
