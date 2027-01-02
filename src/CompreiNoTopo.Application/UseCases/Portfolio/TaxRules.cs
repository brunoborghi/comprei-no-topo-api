namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Receita Federal: P&R IRPF 2026 (renda variável) and ReVar, sections Dados
// Gerais, Detalhamento, Pagamento and Análise de Isenção. This policy covers
// domestic exchange operations by a resident individual, not the annual return.
// v2: listed funds. Sources in openspec/changes/brapi-fonte-principal/validacao.md.
internal static class TaxRules
{
    public const string Edition = "RV-BR-2025-2026.v2";
    public static bool Supports(int year) => year is 2025 or 2026;
    public static decimal Rate(string mode) => mode switch
    {
        "stock" or "common" => 15m,
        "day_trade" or "fii" => 20m,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
    public static decimal EquityExemption(decimal sales, decimal equityGain) =>
        sales <= 20_000m ? Math.Max(0m, equityGain) : 0;
    public static decimal Tax(decimal basis, string mode) =>
        decimal.Round(basis * Rate(mode) / 100m, 2, MidpointRounding.AwayFromZero);

    public const decimal DarfMinimum = 10m;
}

// IRRF is a credit, never a trading expense. Only actual amounts from notes
// are eligible. No amounts are inferred from projected withholding rates.
public sealed record TaxReceipt(int Year, int Month, decimal? Common, decimal? DayTrade,
    decimal? Fii, decimal? Paid, decimal? OpeningSmall);
public sealed record TaxSettlement(decimal? Withheld, decimal? CreditUsed, decimal? CreditBalance,
    decimal? PreviousSmall, decimal? Deferred, decimal? Principal, decimal? Paid, decimal? Outstanding,
    bool Provisional);

internal sealed class TaxCollections
{
    readonly Dictionary<string, decimal> credits = [];
    decimal? deferred = 0;
    bool incompleteCredits;
    bool incompleteCarry = true;

    public TaxSettlement Apply(DateOnly d, TaxBalance[] rows, TaxReceipt? receipt, bool unresolved = false)
    {
        if (d.Month == 1)
        {
            // December IRRF is reviewed in the return or a refund request.
            // Only the small principal rolls over across calendar years.
            credits.Clear();
            incompleteCredits = false;
            if (receipt?.OpeningSmall is { } opening)
            {
                deferred = opening;
                incompleteCarry = false;
            }
        }
        // A sale without a rule may owe tax in the same payment. The other groups are still followed.
        if (unresolved) incompleteCarry = true;
        var prior = deferred;
        decimal? net = 0, retained = 0, discounted = 0;
        var updated = new Dictionary<string, decimal>();
        foreach (var row in rows)
        {
            decimal? amount = row.Mode switch
            {
                "common" => receipt?.Common,
                "day_trade" => receipt?.DayTrade,
                "fii" => receipt?.Fii,
                _ => throw new ArgumentOutOfRangeException(nameof(rows))
            };
            if (amount == null && row.Sales == 0 && row.Result != null) amount = 0;
            retained += amount;
            if (amount == null || row.Estimate == null || incompleteCredits)
            {
                incompleteCredits = true;
                continue;
            }
            var available = credits.GetValueOrDefault(row.Mode) + amount.Value;
            var used = Math.Min(available, row.Estimate.Value);
            updated[row.Mode] = available - used;
            discounted += used;
            net += row.Estimate.Value - used;
        }
        if (incompleteCredits)
        {
            deferred = null;
            return new(retained, null, null, prior, null, null, receipt?.Paid, null, true);
        }
        foreach (var (mode, value) in updated) credits[mode] = value;
        if (rows.Any(r => (r.AssumedOpening || r.EstimatedFees) && r.Sales > 0))
            incompleteCarry = true;
        var total = prior + net;
        deferred = total == null ? null : total < TaxRules.DarfMinimum ? total : 0;
        var principal = total - deferred;
        var outstanding = principal - receipt?.Paid;
        return new(retained, discounted, credits.Values.Sum(), prior, deferred, unresolved ? null : principal,
            receipt?.Paid, unresolved ? null : outstanding, incompleteCarry || outstanding < 0 || total == null);
    }
}

// prova da CI seletiva, descartável
