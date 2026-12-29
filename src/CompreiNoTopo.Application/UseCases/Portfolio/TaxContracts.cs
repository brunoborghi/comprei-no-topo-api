using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// What a fixed income contract paid along the way. An estimate for checking, never an amount due.
public sealed record TaxPayment(decimal PaidBrl, decimal PrincipalBrl, decimal IncomeBrl,
    decimal EstimatedIrRatePct, decimal EstimatedIrBrl, decimal EstimatedIofBrl);

internal static class TaxContracts
{
    private const string Product = "Renda Fixa";

    // A payment need not repeat the contract of its position. Only a contract that pays on the way
    // claims such a row, and only when the ticker has no other.
    public static Func<PortfolioTransaction, PortfolioTransaction> Resolver(PortfolioSnapshot book)
    {
        var owners = book.Transactions.Where(t => t.AssetClass == Product && t.Ticker != null && !string.IsNullOrWhiteSpace(t.CustomProductId))
            .GroupBy(t => t.Ticker!).Where(g => g.Select(t => t.CustomProductId).Distinct().Take(2).Count() == 1 &&
                FixedIncomeYieldEngine.PaysInterest(Paper(book, g.Key, g.First().CustomProductId)))
            .ToDictionary(g => g.Key, g => g.First().CustomProductId);
        return t => t.AssetClass == Product && string.IsNullOrWhiteSpace(t.CustomProductId) && t.Ticker != null &&
            owners.TryGetValue(t.Ticker, out var id) ? t with { CustomProductId = id } : t;
    }

    public static CustomProduct? Paper(PortfolioSnapshot book, string? ticker, string? contract) =>
        FixedIncomeYieldEngine.Contract(book.CustomProducts, book.OwnerId, contract, ticker);

    // The estimate stored with the position comes first. A paper already closed has none, and is accrued at the
    // reference rates: they only weigh one deposit against another, never the income or the age of a deposit.
    public static Dictionary<string, TaxPayment> Payments(PortfolioSnapshot book, CustomProduct paper,
        IEnumerable<PortfolioTransaction> rows, DateOnly through)
    {
        var active = rows.Where(t => t.Status is not ("Cancelado" or "Cancelada")).OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => PortfolioConsolidationEngine.GetSameDaySortRank(t.Type)).ThenBy(t => t.CreatedAt ?? "", StringComparer.Ordinal).ToList();
        if (active.Count == 0 || active.Any(t => !(Math.Abs(t.TotalBrl) <= 1e12))) return [];
        var curve = active.Select(t => t.YieldCurve).FirstOrDefault(c => c != null) ?? new YieldCurveConfig(paper.CurveType, paper.RateValue);
        var name = book.Assets.FirstOrDefault(a => a.Ticker == active[0].Ticker && a.CustomProductId == paper.Id)?.Name ?? paper.Name;
        var made = FixedIncomeYieldEngine.ComputeDetailedAccrual(active, curve, through, ticker: active[0].Ticker, name: name,
            tax: FixedIncomeYieldEngine.ContractTax(paper, active[0].Ticker, name), paysInterest: FixedIncomeYieldEngine.PaysInterest(paper),
            amortizes: FixedIncomeYieldEngine.Amortizes(paper)).Ledger?.Payments ?? [];
        var stored = book.Assets.Where(a => a.Ticker == active[0].Ticker && a.CustomProductId == paper.Id)
            .SelectMany(a => a.FixedIncome?.Payments ?? []);
        return stored.Concat(made).DistinctBy(p => p.Id).ToDictionary(p => p.Id, p => new TaxPayment((decimal)p.PaidBrl, (decimal)p.PrincipalBrl,
            (decimal)p.IncomeBrl, (decimal)p.EstimatedIrRatePct, (decimal)p.EstimatedIrBrl, (decimal)p.EstimatedIofBrl));
    }

    public static string Explain(TaxPayment p)
    {
        var br = CultureInfo.GetCultureInfo("pt-BR");
        var text = p.PrincipalBrl > 0 ? $" Principal devolvido {p.PrincipalBrl.ToString("C2", br)}, sem imposto." : "";
        if (p.IncomeBrl > 0)
            text += $" Rendimento {p.IncomeBrl.ToString("C2", br)} · IR estimado {p.EstimatedIrBrl.ToString("C2", br)}" +
                $" ({p.EstimatedIrRatePct.ToString("0.##", br)}%) · IOF estimado {p.EstimatedIofBrl.ToString("C2", br)}.";
        return text;
    }
}
