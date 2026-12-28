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
    private readonly ILookup<string, IncomeRight> settled;
    private readonly ILookup<string, ConsolidatedDividendEntry> received;

    private static DateOnly Day(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    // A right without a payment date is placed on its ex-date: the feed that announced it never tells when it pays.
    private static string? Placed(IncomeRight right) =>
        right.Status == "missing_payment" ? right.ExDate : right.PaymentDate ?? right.RecordDate;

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
                && InScope(Placed(r)))
            .ToLookup(r => (r.Ticker.ToUpperInvariant(), Placed(r)![..7]));
        settled = (income.IncomeBook?.Rights ?? []).Where(r => r.Status is "paid" or "linked" or "upcoming" or "missing_fx")
            .ToLookup(r => r.Ticker.ToUpperInvariant());
        received = income.Entries.Where(e => e.Status == "Pago" && InScope(e.Date)).ToLookup(e => e.Ticker.ToUpperInvariant());
    }

    /// What is left of the estimate after the sources that know the payment: official rights of
    /// about the same date, or a receipt typed by hand after the ex-date.
    private decimal Uncounted(string ticker, IncomeRight right, DateOnly ex, decimal estimate)
    {
        bool Near(string? date) => DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day) &&
            Math.Abs(day.DayNumber - ex.DayNumber) <= 5;
        // The feed gives one total per distribution; the official source gives one right per
        // installment. Their units are compared as a sum.
        var official = settled[ticker].Where(o => (o.EventId, o.Installment) != (right.EventId, right.Installment) &&
            (Near(o.RecordDate) || Near(o.ExDate)) && double.IsFinite(o.UnitNative) && o.UnitNative > 0)
            .Sum(o => o.UnitNative);
        if (official > 0 && right.UnitNative > 0)
        {
            var share = official / right.UnitNative;
            if (share >= 0.98) return 0;
            estimate = decimal.Round(estimate * (decimal)(1 - share), 2, MidpointRounding.ToEven);
        }
        // A receipt is net of tax the estimate may not know: up to 30% below it is the same money.
        return received[ticker].Any(e => string.IsNullOrWhiteSpace(e.ExDate) &&
            DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", out var paid) && paid >= ex && paid.DayNumber - ex.DayNumber <= 35 &&
            (decimal)e.NetTotalBrl >= estimate * 0.69m && (decimal)e.NetTotalBrl <= estimate * 1.02m) ? 0 : estimate;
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
        var review = month.Any(r => r.Status == "review");
        var announced = false;
        foreach (var right in month.Where(r => r.Status == "missing_payment"))
        {
            var ex = Day(right.ExDate);
            decimal? rate = right.Currency == "BRL" ? 1
                : right.Currency == "USD" ? ObservedReturns.PtaxSale(ex, market?.DailyPtaxSales)?.Rate : null;
            if (rate == null || !double.IsFinite(right.NetNative) || right.NetNative <= 0 ||
                right.NetNative >= (double)decimal.MaxValue / 1e6)
            {
                review = true;
                continue;
            }
            var estimate = decimal.Round((decimal)right.NetNative * rate.Value, 2, MidpointRounding.ToEven);
            estimate = Uncounted(key.Item1, right, ex, estimate);
            if (estimate == 0) continue;
            amount += estimate;
            announced = true;
        }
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
        if (announced) return (amount, "ex_date_income");
        if (market?.EstimatedMonths?.GetValueOrDefault(key) is { } proof && proof.Matches(month, amount))
            return (amount, "income_proof");
        return (amount, reason);
    }
}
