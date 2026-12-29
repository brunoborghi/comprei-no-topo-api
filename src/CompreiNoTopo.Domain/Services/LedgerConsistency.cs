using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

// What changing one row can break in the rows that stay. Both measures are compared before
// and after the change, so a book that was already inconsistent can still be corrected.
public static class LedgerConsistency
{
    // Units sold without being held on the day, by ticker. The order is the one of the consolidation:
    // purchases, then splits, then sales of the same day.
    public static IReadOnlyDictionary<string, double> Uncovered(IEnumerable<PortfolioTransaction> transactions)
    {
        var held = new Dictionary<string, double>(StringComparer.Ordinal);
        var missing = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var t in ConversionLedger.Resolve(transactions)
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) && t.Status is not ("Cancelado" or "Cancelada"))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => PortfolioConsolidationEngine.GetSameDaySortRank(t.Type))
            .ThenBy(t => t.CreatedAt ?? string.Empty, StringComparer.Ordinal))
        {
            var key = t.Ticker!.Trim().ToUpperInvariant();
            var units = held.GetValueOrDefault(key);
            var quantity = Math.Abs(t.Quantity ?? 0);
            switch (t.Type)
            {
                case "Compra" or "Aporte" or "Bonificação" or "Bonificacao": units += quantity; break;
                case "Desdobramento": units = t.EventFactor is > 0 ? units * t.EventFactor.Value : units > 0 ? units + quantity : units; break;
                case "Grupamento":
                    units = t.EventFactor is > 0
                        ? units * (t.EventFactor > 1 ? 1 / t.EventFactor.Value : t.EventFactor.Value)
                        : Math.Max(0, units - quantity);
                    break;
                case "Venda" or "Retirada":
                    // A withdrawal in reais carries interest, which is not a unit of the position.
                    var money = t.Type == "Retirada" && PortfolioConstants.NormalizeAssetClass(t.AssetClass) is "Renda Fixa" or "Previdência / Outros";
                    if (!money && quantity - units > 1e-8)
                        missing[key] = missing.GetValueOrDefault(key) + quantity - units;
                    units = Math.Max(0, units - quantity);
                    break;
            }
            held[key] = units;
        }
        return missing;
    }

    // Rows of a conversion that does not close: they move neither units nor cost.
    public static IReadOnlySet<string> OpenConversions(IEnumerable<PortfolioTransaction> transactions) =>
        ConversionLedger.Resolve(transactions).Where(t => t.Type == ConversionLedger.Open).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
}
