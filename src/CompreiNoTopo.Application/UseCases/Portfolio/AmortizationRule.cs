using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Principal comes back only on a fixed income position whose contract says it amortizes.
internal static class AmortizationRule
{
    public const string Message = "Amortização exige uma posição de renda fixa com contrato que amortiza.";

    // Not one of the types any row may carry: it always passes through Refused as well.
    public static bool Accepts(string type) =>
        type == FixedIncomeYieldEngine.Amortization || PortfolioConstants.ValidTransactionTypes.Contains(type);

    // The first row that has no position to amortize. The purchase may come in with it.
    public static PortfolioTransaction? Refused(PortfolioSnapshot book, IReadOnlyCollection<PortfolioTransaction> rows)
    {
        if (rows.All(t => t.Type != FixedIncomeYieldEngine.Amortization)) return null;
        // Only a purchase makes a position. A row of principal cannot vouch for another one.
        var held = book.Transactions.Concat(rows).Where(t => t.OwnerId == book.OwnerId && t.Type is "Compra" or "Aporte" &&
            t.Status is not ("Cancelado" or "Cancelada") && PortfolioConstants.NormalizeAssetClass(t.AssetClass) == "Renda Fixa")
            .ToLookup(t => t.Ticker?.Trim(), StringComparer.OrdinalIgnoreCase);
        return rows.FirstOrDefault(t =>
        {
            if (t.Type != FixedIncomeYieldEngine.Amortization) return false;
            var position = held[t.Ticker?.Trim()];
            var contract = t.CustomProductId ?? position.Select(p => p.CustomProductId).FirstOrDefault(id => id != null);
            return t.AssetClass != "Renda Fixa" || t.TotalBrl <= 0 || !position.Any() || !FixedIncomeYieldEngine.Amortizes(
                FixedIncomeYieldEngine.Contract(book.CustomProducts, book.OwnerId, contract, t.Ticker));
        });
    }
}
