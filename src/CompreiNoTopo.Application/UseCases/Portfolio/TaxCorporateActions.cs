using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

internal sealed record TaxConversion(string Date, string From, string To, decimal Ratio, decimal? NewCost,
    string Document, string Description)
{
    // Exact dates of the two ledger legs. Never infer a corporate event from an equal price alone.
    static readonly TaxConversion[] Catalog = [
        new("2025-07-22", "MALL11", "PMLL11", 1, null,
            "https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id=1152285#page=25",
            "Mudança de código. Custo de aquisição mantido."),
        new("2025-12-02", "IRDM11", "IRIM15", 0.884794245m, 83.3946076m,
            "https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id=1048914#page=1",
            "Liquidação de IRDM11. Confira separadamente caixa, frações, custo anterior e retenções no informe."),
        new("2025-12-10", "IRIM15", "IRIM11", 1, null,
            "https://iridiumgestao.com.br/wp-content/uploads/2025/12/Relatorio-Mensal-IRIM-202511.pdf#page=4",
            "Conversão de recibos. Mantido o custo fiscal dos recibos.")];

    public static TaxConversion? Candidate(PortfolioTransaction tx) =>
        tx.AssetClass == "FIIs" ? Catalog.FirstOrDefault(c => c.Date == tx.Date &&
            (tx.Ticker == c.From && tx.Type == "Venda" || tx.Ticker == c.To && tx.Type == "Compra")) : null;

    public static IEnumerable<(TaxConversion Action, PortfolioTransaction Exit, PortfolioTransaction Entry)>
        Match(IEnumerable<PortfolioTransaction> source)
    {
        foreach (var group in source.Where(t => Candidate(t) != null).GroupBy(Candidate))
        {
            var action = group.Key!;
            if (group.Count() != 2 || group.Any(t => t.Currency != "BRL" || t.Status != "Confirmado"
                || t.FeesBrl != 0 || t.Quantity is not (> 0 and <= 1e12) || t.Quantity % 1 != 0
                || t.TotalBrl is not (> 0 and <= 1e12))) continue;
            var exit = group.FirstOrDefault(t => t.Type == "Venda");
            var entry = group.FirstOrDefault(t => t.Type == "Compra");
            if (exit == null || entry == null || exit.TotalBrl != entry.TotalBrl ||
                decimal.Floor((decimal)exit.Quantity!.Value * action.Ratio) != (decimal)entry.Quantity!.Value) continue;
            yield return (action, exit, entry);
        }
    }

    public string Explain(decimal qty, decimal received, decimal? cost)
    {
        var br = CultureInfo.GetCultureInfo("pt-BR");
        var summary = $"{Description} {qty} → {received} cotas. Custo de entrada " +
            (cost == null ? "a conferir." : cost.Value.ToString("C2", br) + ".");
        if (NewCost == null) return summary;
        return summary + $" Valor por cota R$ {NewCost.Value.ToString("N7", br)}. " +
            $"Caixa bruto previsto {(qty * 4.306051918m).ToString("C2", br)}. Fração {(qty * Ratio - received).ToString("N8", br)}.";
    }
}
