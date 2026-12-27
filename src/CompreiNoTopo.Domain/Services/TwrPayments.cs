using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record PaymentComparison(int Matched, int ReferenceOnly, int BookOnly, int DifferentAmount);

/// Complete cash reference for one owner and inclusive payment-date window.
/// The returned copy is only for daily performance. Its book and totals remain official.
public sealed record TwrPayments(string OwnerId, DateOnly From, DateOnly Through,
    IReadOnlyList<ConsolidatedDividendEntry> Entries)
{
    public IReadOnlySet<string>? CoveredSymbols { get; init; }
    public DividendsConsolidatedSummary Select(string ownerId, DividendsConsolidatedSummary official)
    {
        if (string.IsNullOrWhiteSpace(ownerId) || !string.Equals(ownerId, OwnerId, StringComparison.Ordinal))
            return official;

        if (From == default || From > Through || Entries is not { Count: > 0 })
            throw new InvalidDataException("Invalid payment reference window.");

        var selected = new List<ConsolidatedDividendEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            if (entry is null || entry.Status != "Pago" || string.IsNullOrWhiteSpace(entry.Ticker) ||
                string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id) || !Covered(entry.Date) ||
                !double.IsFinite(entry.NetTotalBrl) || entry.NetTotalBrl < 0 ||
                entry.NetTotalBrl >= (double)decimal.MaxValue)
                throw new InvalidDataException("Invalid or duplicate reference payment.");

            selected.Add(entry with { Id = "investidor10:" + entry.Id });
        }

        // IDs are source-local. Official conflicts must still be visible to DailyTwr.
        foreach (var entry in official.Entries)
        {
            if (entry.Status != "Pago") selected.Add(entry);
            else if (!Covered(entry.Date) || CoveredSymbols?.Contains(entry.Ticker) == false)
                selected.Add(entry with { Id = "official:" + entry.Id });
        }
        return official with { Entries = selected };
    }

    // Compare cash by payment date, not entitlement date. Split installments
    // and different source IDs do not imply additional cash.
    internal Dictionary<string, PaymentComparison> Compare(DividendsConsolidatedSummary book, DateOnly end)
    {
        var cutoff = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = Entries.Select(e => (Entry: e, Reference: true))
            .Concat(book.Entries.Where(e => e.Status == "Pago" && Covered(e.Date) &&
                CoveredSymbols?.Contains(e.Ticker) != false).Distinct()
                .Select(e => (Entry: e, Reference: false)))
            .Where(x => string.CompareOrdinal(x.Entry.Date, cutoff) <= 0);
        return rows.GroupBy(x => x.Entry.Date[..7]).ToDictionary(m => m.Key, m =>
        {
            int matched = 0, referenceOnly = 0, bookOnly = 0, different = 0;
            foreach (var group in m.GroupBy(x => (x.Entry.Date, x.Entry.Ticker.Trim().ToUpperInvariant())))
            {
                if (!group.Any(x => x.Reference)) bookOnly++;
                else if (group.All(x => x.Reference)) referenceOnly++;
                else if (Math.Abs(group.Sum(x => (x.Reference ? 1 : -1) * x.Entry.NetTotalBrl)) <= 0.01000001)
                    matched++;
                else different++;
            }
            return new PaymentComparison(matched, referenceOnly, bookOnly, different);
        });
    }

    private bool Covered(string date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            throw new InvalidDataException("Invalid payment date.");
        return day >= From && day <= Through;
    }
}
