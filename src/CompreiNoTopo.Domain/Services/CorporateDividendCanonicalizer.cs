using System.Globalization;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

/// <summary>
/// Collapses multi-source cash dividends into one economic payment per ticker.
/// Stocks/BDRs match by kind, nearby ex-date and amount. FIIs collapse by competence month.
/// Source rank: b3 &gt; brapi &gt; yahoo &gt; cvm.
/// </summary>
public static class CorporateDividendCanonicalizer
{
    private static readonly HashSet<string> KnownB3Units = new(StringComparer.OrdinalIgnoreCase)
    {
        "KLBN11", "SANB11", "TAEE11", "BPAC11", "ENGI11", "ALUP11", "SAPR11",
        "BRBI11", "IGTI11", "SULA11", "TIET11", "AESB11", "CPLE11", "CMIG11"
    };

    public static bool UsesFiiCompetenceCollapse(string? assetClass, string? ticker = null)
    {
        if (!string.IsNullOrWhiteSpace(assetClass) &&
            PortfolioConstants.NormalizeAssetClass(assetClass)
                .Equals("FIIs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(assetClass) && !string.IsNullOrWhiteSpace(ticker))
        {
            return LooksLikeListedFiiTicker(ticker);
        }

        return false;
    }

    public static bool LooksLikeListedFiiTicker(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant();
        if (clean.Length is < 6 or > 7) return false;
        if (!clean.EndsWith("11", StringComparison.Ordinal) &&
            !clean.EndsWith("11B", StringComparison.Ordinal))
        {
            return false;
        }

        return !KnownB3Units.Contains(clean);
    }

    public static List<HistoricalDividendEvent> Canonicalize(
        IReadOnlyList<HistoricalDividendEvent> events,
        string? assetClass = null,
        string? ticker = null)
    {
        if (events.Count <= 1) return events.ToList();
        if (events.Any(e => !string.IsNullOrWhiteSpace(e.EventId)))
        {
            var rows = events.Where(e => !string.IsNullOrWhiteSpace(e.EventId)).ToList();
            var numbers = rows.GroupBy(e => e.EventId!)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Installment).ToHashSet());
            var identified = rows.GroupBy(e => (e.EventId, e.Installment, e.IsJcp))
                .SelectMany(g => ByPaymentDate(g, numbers[g.Key.EventId!]));
            return identified.Concat(Canonicalize(events.Where(e => string.IsNullOrWhiteSpace(e.EventId)).ToList(), assetClass, ticker))
                .OrderBy(e => e.ExDate).ThenBy(e => e.PaymentDate).ToList();
        }

        var indexed = events
            .Select((ev, index) => (Event: ev, Index: index))
            .Where(x => x.Event.AmountPerShare > 0)
            .ToList();

        if (indexed.Count == 0) return [];

        var kept = UsesFiiCompetenceCollapse(assetClass, ticker)
            ? CollapseFiis(indexed)
            : CollapseListed(indexed);

        return kept
            .OrderBy(x => x.Event.ExDate)
            .ThenBy(x => x.Event.PaymentDate ?? x.Event.ExDate)
            .Select(x => x.Event)
            .ToList();
    }

    /// <summary>
    /// The latest revision of one identity. A source whose identity leaves the payment date out gives
    /// equal installments the same key: each date is one payment. The first keeps the key, because
    /// saved overrides and links point to it; the others take the next numbers the event does not use.
    /// </summary>
    private static HistoricalDividendEvent[] ByPaymentDate(
        IEnumerable<HistoricalDividendEvent> group, HashSet<string> numbers)
    {
        var latest = group.GroupBy(e => e.Revision).MaxBy(g => g.Key)!.ToArray();
        var dated = latest.Where(e => e.PaymentDate != null).DistinctBy(e => e.PaymentDate)
            .OrderBy(e => e.PaymentDate).ToArray();
        if (dated.Length == 0) return [latest[0]];
        var next = int.TryParse(dated[0].Installment, NumberStyles.None, CultureInfo.InvariantCulture, out var first) ? first : 1;
        for (var i = 1; i < dated.Length; i++)
        {
            string number;
            do number = (++next).ToString(CultureInfo.InvariantCulture); while (!numbers.Add(number));
            dated[i] = dated[i] with { Installment = number };
        }
        return dated;
    }

    /// <summary>
    /// A feed that never tells when it pays publishes one total per distribution, dated around the
    /// official ex-date. What another source already settled is taken out of that total. Apply it
    /// once, on the list that is about to be read: a second pass would take the remainder too.
    /// A remainder is an installment still to come only when its share of the total is its own.
    /// The same share settled in another distribution means the two sources count the unit
    /// differently (a split, a bonus, a change of class): the total is that same money.
    /// </summary>
    public static List<HistoricalDividendEvent> WithoutSettled(IReadOnlyList<HistoricalDividendEvent> events)
    {
        var taken = new HashSet<HistoricalDividendEvent>(ReferenceEqualityComparer.Instance);
        var result = new List<HistoricalDividendEvent>(events.Count);
        var partial = new List<(HistoricalDividendEvent Event, double Paid)>();
        foreach (var ev in events.OrderBy(e => e.PaymentDate == null).ThenBy(e => e.ExDate))
        {
            if (ev.PaymentDate != null || ev.AmountPerShare <= 0) { result.Add(ev); continue; }
            bool Near(DateOnly? day) => day is { } d && Math.Abs(d.DayNumber - ev.ExDate.DayNumber) <= 5;
            var settled = events.Where(o => o.PaymentDate != null && o.AmountPerShare > 0 && !taken.Contains(o) &&
                !string.Equals(o.Source, ev.Source, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.Currency, ev.Currency, StringComparison.OrdinalIgnoreCase) &&
                (Near(o.ExDate) || Near(o.RecordDate))).ToArray();
            if (settled.Length == 0) { result.Add(ev); continue; }
            foreach (var o in settled) taken.Add(o);
            var paid = settled.Sum(o => o.AmountPerShare);
            if (paid < ev.AmountPerShare * 0.98) partial.Add((ev, paid));
        }
        foreach (var (ev, paid) in partial)
        {
            var share = paid / ev.AmountPerShare;
            if (!partial.Any(o => !ReferenceEquals(o.Event, ev) && Math.Abs(o.Paid / o.Event.AmountPerShare - share) <= 0.01))
                result.Add(ev with { AmountPerShare = ev.AmountPerShare - paid });
        }
        return result.OrderBy(e => e.ExDate).ThenBy(e => e.PaymentDate ?? e.ExDate).ToList();
    }

    public static List<int> SelectCanonicalIndices(
        IReadOnlyList<HistoricalDividendEvent> events,
        string? assetClass = null,
        string? ticker = null)
    {
        if (events.Count == 0) return [];

        var indexed = events
            .Select((ev, index) => (Event: ev, Index: index))
            .Where(x => x.Event.AmountPerShare > 0)
            .ToList();

        if (indexed.Count == 0) return [];
        if (indexed.Count == 1) return [indexed[0].Index];

        var kept = UsesFiiCompetenceCollapse(assetClass, ticker)
            ? CollapseFiis(indexed)
            : CollapseListed(indexed);

        return kept
            .OrderBy(x => x.Event.ExDate)
            .ThenBy(x => x.Event.PaymentDate ?? x.Event.ExDate)
            .Select(x => x.Index)
            .ToList();
    }

    private static List<(HistoricalDividendEvent Event, int Index)> CollapseFiis(
        List<(HistoricalDividendEvent Event, int Index)> events)
    {
        return events
            .GroupBy(x => CompetenceKey(x.Event), StringComparer.Ordinal)
            .Select(group => PickWinner(group.ToList()))
            .ToList();
    }

    private static List<(HistoricalDividendEvent Event, int Index)> CollapseListed(
        List<(HistoricalDividendEvent Event, int Index)> events)
    {
        var ordered = events
            .OrderByDescending(x => SourceRank(x.Event.Source))
            .ThenBy(x => x.Event.ExDate)
            .ThenBy(x => x.Index)
            .ToList();

        var kept = new List<(HistoricalDividendEvent Event, int Index)>();
        foreach (var candidate in ordered)
        {
            if (kept.Any(existing => SameListedPayment(existing.Event, candidate.Event)))
            {
                continue;
            }

            kept.Add(candidate);
        }

        return kept;
    }

    private static (HistoricalDividendEvent Event, int Index) PickWinner(
        List<(HistoricalDividendEvent Event, int Index)> group) =>
        group
            .OrderByDescending(x => SourceRank(x.Event.Source))
            .ThenByDescending(x => x.Event.PaymentDate.HasValue)
            .ThenBy(x => x.Index)
            .First();

    private static string CompetenceKey(HistoricalDividendEvent ev)
    {
        var competence = ev.PaymentDate ?? ev.ExDate;
        return $"{competence.Year:D4}-{competence.Month:D2}|{(ev.IsJcp ? "jcp" : "dividend")}";
    }

    private static bool SameListedPayment(HistoricalDividendEvent a, HistoricalDividendEvent b)
    {
        if (a.IsJcp != b.IsJcp && string.Equals(a.Source, b.Source, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Math.Abs(a.ExDate.DayNumber - b.ExDate.DayNumber) > 3) return false;
        // Same ex-date and amount can still be two installments when B3 publishes distinct payment dates.
        if (a.PaymentDate is not null && b.PaymentDate is not null && a.PaymentDate != b.PaymentDate)
        {
            return false;
        }
        return AmountsClose(a.AmountPerShare, b.AmountPerShare);
    }

    private static bool AmountsClose(double a, double b)
    {
        var delta = Math.Abs(a - b);
        // Absolute 0.5 cent keeps rounding twins together without collapsing
        // distinct JCP legs such as B3SA3 0.08 vs 0.07.
        if (delta <= 0.005) return true;
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return scale > 0 && delta / scale <= 0.01;
    }

    private static int SourceRank(string? source)
    {
        var key = (source ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "b3" => 4,
            "brapi" => 3,
            "yahoo" => 2,
            "cvm" => 1,
            _ => 0
        };
    }

}
