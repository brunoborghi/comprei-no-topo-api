using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record FireGoal(double MonthlyIncomeBrl, double SwrPct, long Revision);
public sealed record FireIncome(string Source, string FromExclusive, string Through, bool Complete,
    double? ReceivedBrl, int PaidCount, double? AnnouncedBrl, int AnnouncedCount,
    int Unresolved, int EstimatedTaxCount, string[] Origins, string[] FxReferences);
public sealed record FireReference(FireGoal? Goal, FireIncome? Income)
{
    public static FireGoal? ReadGoal(IReadOnlyDictionary<string, object>? data)
    {
        if (data == null || !data.TryGetValue("revision", out var revision) || revision is not long version || version < 1 ||
            !data.TryGetValue("monthlyIncomeBrl", out var income) || income is not (double or long) ||
            !data.TryGetValue("swrPct", out var rate) || rate is not (double or long)) return null;
        var amount = Convert.ToDouble(income, CultureInfo.InvariantCulture);
        var swr = Convert.ToDouble(rate, CultureInfo.InvariantCulture);
        return amount is > 0 and <= 1000000000 && swr is >= 3 and <= 7 ? new(amount, swr, version) : null;
    }

    private static bool Day(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    public static FireIncome? ReadIncome(IncomeBook? book)
    {
        if (book is not { Version: "income.v1" } || !Day(book.FromExclusive, out var start) ||
            !Day(book.Through, out var end) || end.Year < 2 || start != end.AddMonths(-12)) return null;
        var paid = 0; var announced = 0; var estimated = 0;
        decimal received = 0, upcoming = 0;
        var sources = new SortedSet<string>(StringComparer.Ordinal);
        var fx = new SortedSet<string>(StringComparer.Ordinal);
        var open = new HashSet<(string, string, string)>();
        foreach (var group in book.Rights.GroupBy(r => (r.Ticker, r.EventId, r.Installment)))
        {
            var r = group.First();
            if (group.Count() != 1 || !Day(r.PaymentDate, out var payment)) { open.Add(group.Key); continue; }
            if (payment <= start) continue;
            if (r.NetBrl is not double value || !double.IsFinite(value) || Math.Abs(value) > 1e16 ||
                string.IsNullOrWhiteSpace(r.Source) ||
                (r.Currency != "BRL" && (r.Fx is not > 0 || !double.IsFinite(r.Fx.Value) || string.IsNullOrWhiteSpace(r.FxSource))) ||
                (payment <= end ? r.Status != "paid" : r.Status != "upcoming")) { open.Add(group.Key); continue; }
            if (payment <= end) { paid++; received += (decimal)value; }
            else { announced++; upcoming += (decimal)value; }
            if (r.EstimatedTax) estimated++;
            sources.Add(r.Source);
            if (r.Currency != "BRL") fx.Add($"{r.Currency} · {r.FxSource} · {r.FxMonth ?? "data indisponível"}");
        }
        // The rights are cut to the latest ones. The open ones come from the whole history.
        open.UnionWith((book.Unresolved ?? []).Select(r => (r.Ticker, r.EventId, r.Installment)));
        var missing = open.Count;
        // The rights come from the latest to the oldest. One cut inside the window leaves payments out.
        var cut = book.RightsTotal > book.Rights.Count && book.Rights.Count > 0 &&
            string.CompareOrdinal(book.Rights[^1].RecordDate, book.FromExclusive) > 0;
        var complete = book.Complete && missing == 0 && !cut;
        return new(book.Version, book.FromExclusive, book.Through, complete,
            paid > 0 || complete ? (double)received : null, paid, announced > 0 || complete ? (double)upcoming : null, announced,
            missing, estimated, sources.ToArray(), fx.ToArray());
    }

    public static PortfolioSnapshot Attach(PortfolioSnapshot snapshot, bool enabled = true)
    {
        if (!enabled) return snapshot with { Fire = null };
        var income = snapshot.Coverage is { Status: not "current" } ? null : ReadIncome(snapshot.ConsolidatedSummary?.DividendsSummary?.IncomeBook);
        return snapshot with { Fire = new(snapshot.Fire?.Goal, income) };
    }
}