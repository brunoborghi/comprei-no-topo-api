using System.Globalization;

namespace CompreiNoTopo.Domain.Services;

/// One documented distribution: who was eligible, when it was paid and how much per unit.
public sealed record PaymentEvidence(string Ticker, DateOnly Eligibility, DateOnly Pay, double Rate, string Currency);

/// One right of a ticker. Paid is the date already known; without it the right looks for one.
internal sealed record PaymentRight(DateOnly Ex, double Unit, double Gross, string Currency, DateOnly? Paid);

/// Finds the payment date of the rights whose source never publishes it. Only the date comes from
/// here: the value stays quantity times unit amount. Every document or receipt serves one right.
internal static class PaymentDates
{
    public const string Evidence = "payment_date_evidence";
    public const string Reference = "reference_payment_date";

    /// Receipts are net of a tax the gross may not know. Same range as ManagementIncome.
    public static bool SameMoney(double net, double expected) => net >= expected * 0.69 && net <= expected * 1.02;

    private static int Days(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber;

    /// The answer is keyed by the position of the right in the list.
    public static Dictionary<int, (DateOnly Day, string Source)> Resolve(string ticker, string owner,
        IReadOnlyList<PaymentRight> rights, ConsolidationMarketContext market)
    {
        var found = new Dictionary<int, (DateOnly Day, string Source)>();
        if (rights.All(r => r.Paid != null)) return found;
        bool Open(int i) => rights[i].Paid == null && !found.ContainsKey(i);

        var documents = (market.PaymentEvidence ?? []).Where(d => Same(d.Ticker, ticker)).Distinct().ToList();
        static bool Same(string a, string b) => a.Trim().Equals(b, StringComparison.OrdinalIgnoreCase);
        static bool Describes(PaymentEvidence d, PaymentRight r) => Same(d.Currency, r.Currency) &&
            Math.Abs(Days(r.Ex, d.Eligibility)) <= 5 && Math.Abs(d.Rate - r.Unit) <= d.Rate * 0.02 + 1e-12;
        // A document that a dated right already is cannot date its twin.
        foreach (var right in rights.Where(r => r.Paid != null))
            if (documents.FindIndex(d => d.Pay == right.Paid && Describes(d, right)) is >= 0 and var known) documents.RemoveAt(known);
        var used = new HashSet<int>();
        foreach (var (i, d) in Enumerable.Range(0, rights.Count).Where(Open)
                     .SelectMany(i => Enumerable.Range(0, documents.Count).Where(d => Describes(documents[d], rights[i])).Select(d => (i, d)))
                     .OrderBy(x => Math.Abs(Days(rights[x.i].Ex, documents[x.d].Eligibility)))
                     .ThenBy(x => Math.Abs(documents[x.d].Rate - rights[x.i].Unit))
                     .ThenBy(x => documents[x.d].Pay).ThenBy(x => x.i).ToArray())
            if (Open(i) && used.Add(d)) found[i] = (documents[d].Pay, Evidence);

        if (market.InvestorPayments is not { } reference || reference.OwnerId != owner ||
            reference.CoveredSymbols?.Any(s => Same(s, ticker)) == false) return found;
        var receipts = reference.Entries.Where(e => Same(e.Ticker, ticker) && e.Status == "Pago" && e.NetTotalBrl > 0)
            .Select(e => (Day: DateOnly.ParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture), Net: e.NetTotalBrl, e.Id))
            .OrderBy(e => e.Day).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
        double? Fx(string currency, DateOnly day) => currency == "BRL" ? 1 : currency != "USD" ? null :
            (double?)ObservedReturns.PtaxSale(day, market.DailyPtaxSales)?.Rate ??
            (market.MonthlyUsdBrl?.TryGetValue(day.ToString("yyyy-MM", CultureInfo.InvariantCulture), out var month) == true && month > 0 ? month : null);
        bool Pays(int e, PaymentRight r) => Fx(r.Currency.ToUpperInvariant(), receipts[e].Day) is { } fx && SameMoney(receipts[e].Net, r.Gross * fx);
        var spent = new HashSet<int>();
        // Rights with a known date take their own receipt first, so it cannot date another right.
        var dated = Enumerable.Range(0, rights.Count).Where(i => !Open(i)).Select(i => (i, Paid: rights[i].Paid ?? found[i].Day)).ToArray();
        var settled = new HashSet<int>();
        foreach (var (i, e) in dated.SelectMany(x => Enumerable.Range(0, receipts.Length)
                         .Where(e => Math.Abs(Days(x.Paid, receipts[e].Day)) <= 5 && Pays(e, rights[x.i]))
                         .Select(e => (x.i, e, Distance: Math.Abs(Days(x.Paid, receipts[e].Day)))))
                     .OrderBy(x => x.Distance).ThenBy(x => x.i).ThenBy(x => x.e).Select(x => (x.i, x.e)).ToArray())
            if (!settled.Contains(i) && spent.Add(e)) settled.Add(i);
        foreach (var (i, e) in Enumerable.Range(0, rights.Count).Where(Open)
                     .SelectMany(i => Enumerable.Range(0, receipts.Length)
                         .Where(e => Days(rights[i].Ex, receipts[e].Day) is >= 0 and <= 90 && Pays(e, rights[i])).Select(e => (i, e)))
                     .OrderBy(x => Days(rights[x.i].Ex, receipts[x.e].Day)).ThenBy(x => x.i).ThenBy(x => x.e).ToArray())
            if (Open(i) && spent.Add(e)) found[i] = (receipts[e].Day, Reference);
        return found;
    }
}
