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

    private sealed record Cash(DateOnly Day, double Net, bool Usd, bool Counted);
    private const int Window = 5;

    // Only the book knows that the money was in dollars, at the exchange rate of another day.
    private static bool SameValue(Cash file, Cash book) =>
        Math.Abs(file.Net - book.Net) <= Math.Max(0.05, Math.Abs(book.Net) * (book.Usd ? 0.05 : 0.02)) + 1e-8;

    // Compare cash by payment date, not entitlement date. Split installments
    // and different source IDs do not imply additional cash.
    internal Dictionary<string, PaymentComparison> Compare(DividendsConsolidatedSummary book, DateOnly end)
    {
        static string Symbol(ConsolidatedDividendEntry e) => e.Ticker.Trim().ToUpperInvariant();
        static Cash Read(ConsolidatedDividendEntry e, bool counted) => new(DateOnly.ParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            e.NetTotalBrl, string.Equals(e.Currency, "USD", StringComparison.OrdinalIgnoreCase), counted);
        var file = Entries.Select(e => (Key: Symbol(e), Cash: Read(e, true))).Where(x => x.Cash.Day <= end).ToLookup(x => x.Key, x => x.Cash);
        // A payment just outside the window of the file may match one inside it. Alone it is not a difference.
        var ledger = book.Entries.Where(e => e.Status == "Pago" && CoveredSymbols?.Contains(e.Ticker) != false).Distinct()
            .Select(e => (Key: Symbol(e), Cash: Read(e, Covered(e.Date))))
            .Where(x => x.Cash.Day <= end && x.Cash.Day.DayNumber >= From.DayNumber - Window && x.Cash.Day.DayNumber <= Through.DayNumber + Window)
            .ToLookup(x => x.Key, x => x.Cash);
        var months = new Dictionary<string, PaymentComparison>();
        void Count(DateOnly day, int matched = 0, int fileOnly = 0, int bookOnly = 0, int different = 0)
        {
            var month = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var old = months.GetValueOrDefault(month) ?? new(0, 0, 0, 0);
            months[month] = new(old.Matched + matched, old.ReferenceOnly + fileOnly, old.BookOnly + bookOnly, old.DifferentAmount + different);
        }
        foreach (var key in file.Select(g => g.Key).Union(ledger.Select(g => g.Key)))
        {
            var open = file[key].ToList();
            var known = ledger[key].ToList();
            static List<Cash> ByDay(IEnumerable<Cash> rows) => rows.GroupBy(c => c.Day)
                .Select(g => new Cash(g.Key, g.Sum(c => c.Net), g.Any(c => c.Usd), g.All(c => c.Counted))).ToList();
            // The same day and the same total, in however many credits.
            foreach (var day in ByDay(open))
                if (ByDay(known).Find(b => b.Day == day.Day) is { } same && SameValue(day, same))
                {
                    Count(day.Day, matched: 1);
                    open.RemoveAll(c => c.Day == day.Day);
                    known.RemoveAll(c => c.Day == day.Day);
                }
            // The value goes first, so two payments of one week are not crossed. Then the nearest.
            void Pair(bool sameValue)
            {
                var pairs = open.SelectMany((f, i) => known.Select((b, j) => (F: f, B: b, I: i, J: j, Days: Math.Abs(f.Day.DayNumber - b.Day.DayNumber))))
                    .Where(p => p.Days <= Window && (sameValue ? SameValue(p.F, p.B) : p.B.Counted))
                    .OrderBy(p => p.Days).ThenBy(p => Math.Abs(p.F.Net - p.B.Net)).ThenBy(p => p.F.Day).ThenBy(p => p.B.Day).ToArray();
                HashSet<int> files = [], books = [];
                foreach (var p in pairs)
                {
                    if (files.Contains(p.I) || books.Contains(p.J)) continue;
                    files.Add(p.I);
                    books.Add(p.J);
                    Count(p.F.Day, matched: sameValue ? 1 : 0, different: sameValue ? 0 : 1);
                }
                open = open.Where((_, i) => !files.Contains(i)).ToList();
                known = known.Where((_, j) => !books.Contains(j)).ToList();
            }
            Pair(true);
            (open, known) = (ByDay(open), ByDay(known));
            Pair(true);
            Pair(false);
            foreach (var f in open) Count(f.Day, fileOnly: 1);
            foreach (var b in known.Where(b => b.Counted)) Count(b.Day, bookOnly: 1);
        }
        return months;
    }

    private bool Covered(string date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            throw new InvalidDataException("Invalid payment date.");
        return day >= From && day <= Through;
    }
}
