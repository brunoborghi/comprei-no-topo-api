using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

// Only explicit pairs in the same book are eligible. Do not infer a conversion
// from two unrelated trades or use the provider's reference value as cost.
internal static class ConversionLedger
{
    internal const string Open = "Conversão pendente";

    internal static List<PortfolioTransaction> Resolve(IEnumerable<PortfolioTransaction> source)
    {
        var rows = source as List<PortfolioTransaction> ?? source.ToList();
        if (!rows.Any(t => t.Group == "Conversão")) return rows;
        var result = rows.ToList();
        static string Key(PortfolioTransaction t) => t.Ticker?.Trim().ToUpperInvariant() ?? "";
        var active = rows.Select((tx, index) => (tx, index))
            .Where(x => x.tx.Status is not ("Cancelado" or "Cancelada" or "A Receber"));
        foreach (var day in active.Where(x => x.tx.Group == "Conversão")
            .GroupBy(x => (x.tx.OwnerId, x.tx.Date)).OrderBy(g => g.Key.Date, StringComparer.Ordinal))
        {
            foreach (var x in day) result[x.index] = x.tx with { Type = Open };
            if (day.Count() != 2 || day.Count(x => x.tx.Type == "Venda") != 1 || day.Count(x => x.tx.Type == "Compra") != 1) continue;
            var outgoing = day.Single(x => x.tx.Type == "Venda");
            var incoming = day.Single(x => x.tx.Type == "Compra");
            var sell = outgoing.tx;
            var buy = incoming.tx;
            if (Key(sell) == "" || Key(buy) == "" || Key(sell) == Key(buy) || sell.AssetClass != buy.AssetClass ||
                day.Any(x => x.tx.Currency != "BRL" || x.tx.Quantity is not > 0 || x.tx.FeesBrl != 0 || x.tx.TotalBrl <= 0) ||
                Math.Abs(sell.TotalBrl - buy.TotalBrl) > 0.01 ||
                active.Any(x => x.tx.OwnerId == sell.OwnerId && x.tx.Date == sell.Date && x.tx.Group != "Conversão" &&
                    (Key(x.tx) == Key(sell) || Key(x.tx) == Key(buy)))) continue;
            decimal units = 0, cost = 0;
            bool valid = true;
            foreach (var t in result.Where(t => t.OwnerId == sell.OwnerId && Key(t) == Key(sell) &&
                string.CompareOrdinal(t.Date, sell.Date) < 0 && t.Status is not ("Cancelado" or "Cancelada" or "A Receber"))
                .OrderBy(t => t.Date, StringComparer.Ordinal).ThenBy(t => t.Type is "Compra" or "Aporte" ? 0 : t.Type is "Venda" or "Retirada" ? 2 : 1))
            {
                var n = (decimal)Math.Abs(t.Quantity ?? 0);
                if (t.Currency != "BRL" || t.AssetClass != sell.AssetClass) { valid = false; break; }
                switch (t.Type)
                {
                    case "Compra":
                    case "Aporte":
                    case "Bonificação":
                    case "Bonificacao":
                        units += n; cost += (decimal)(Math.Abs(t.TotalBrl) + Math.Abs(t.FeesBrl)); break;
                    case "Venda":
                    case "Retirada":
                        if (n > units || units == 0) { valid = false; break; }
                        cost *= (units - n) / units; units -= n; break;
                    case "Desdobramento": units = t.EventFactor is > 0 ? units * (decimal)t.EventFactor.Value : units + n; break;
                    case "Grupamento": units = t.EventFactor is > 0 ? units * (decimal)(t.EventFactor > 1 ? 1 / t.EventFactor.Value : t.EventFactor.Value) : units - n; break;
                    case "Dividendo": case "JCP": case "Rendimento": break;
                    default: valid = false; break;
                }
                if (!valid || units < 0) { valid = false; break; }
            }
            var quantity = (decimal)sell.Quantity!.Value;
            if (!valid || units < quantity || cost <= 0) continue;
            var carried = (double)(cost * quantity / units);
            result[outgoing.index] = sell with { TotalBrl = carried };
            result[incoming.index] = buy with { TotalBrl = carried };
        }
        return result;
    }
}
