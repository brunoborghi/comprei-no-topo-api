using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

// Cash scenario only. An empty sum means no known receipts, never proof of no distributions.
public sealed class ManagementIncome
{
    private readonly ConsolidationMarketContext? market;
    private readonly DateOnly through;
    private readonly bool hasBook;
    private readonly ILookup<(string, string), ConsolidatedDividendEntry> payments;
    private readonly ILookup<(string, string), IncomeRight> rights;

    private bool InScope(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
        && day <= through;

    public ManagementIncome(DividendsConsolidatedSummary income, ConsolidationMarketContext? context, DateOnly end)
    {
        market = context;
        through = end;
        hasBook = income.IncomeBook != null;
        payments = income.Entries.Where(e => e.Status == "Pago" && InScope(e.Date))
            .ToLookup(e => (e.Ticker.ToUpperInvariant(), e.Date[..7]));
        rights = (income.IncomeBook?.Rights ?? []).Where(r => r.Status is not ("ignored" or "upcoming")
                && InScope(r.PaymentDate ?? r.RecordDate))
            .ToLookup(r => (r.Ticker.ToUpperInvariant(), (r.PaymentDate ?? r.RecordDate)[..7]));
    }

    public (decimal? Amount, string? Estimate) Resolve(string ticker, ReturnInput input)
    {
        if (input.Income is decimal observed) return (observed, null);
        var key = (ticker.ToUpperInvariant(), input.Month);
        var month = rights[key];
        var rows = payments[key].GroupBy(e => e.Id).ToArray();
        if (rows.Any(g => g.Distinct().Skip(1).Any())) return (null, "income_conflict");
        var cash = rows.Select(g => g.First()).ToArray();
        if (cash.Any(e => !double.IsFinite(e.NetTotalBrl) || e.NetTotalBrl < 0 ||
                          e.NetTotalBrl >= (double)decimal.MaxValue)) return (null, "income_conflict");
        if (!hasBook && cash.Length == 0) return (null, "missing_income_book");

        // Linked rights already have a manual entry. Never add the archive to the ledger.
        var amount = cash.Sum(e => (decimal)e.NetTotalBrl);
        var reason = "known_payments_only";
        var review = month.Any(r => r.Status is "review" or "missing_payment");
        foreach (var group in month.Where(r => r.Status == "missing_fx").GroupBy(r => (r.EventId, r.Installment)))
        {
            var right = group.First();
            if (group.Count() != 1 || right.Currency != "USD" || right.PaymentDate == null ||
                !double.IsFinite(right.NetNative) || right.NetNative <= 0 ||
                cash.Any(e => e.Date == right.PaymentDate && e.Type == right.Type) ||
                ObservedReturns.PtaxSale(DateOnly.ParseExact(right.PaymentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    market?.DailyPtaxSales) is not { } quote)
            {
                review = true;
                continue;
            }
            amount += decimal.Round((decimal)right.NetNative * quote.Rate, 2, MidpointRounding.ToEven);
            reason = "income_ptax";
        }
        if (review) return (amount, "income_review");
        if (market?.EstimatedMonths?.GetValueOrDefault(key) is { } proof && proof.Matches(month, amount))
            return (amount, "income_proof");
        return (amount, reason);
    }
}
