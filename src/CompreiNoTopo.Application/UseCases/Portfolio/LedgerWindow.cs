using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record LedgerRange(string From, string To, int Take, string? After, bool EndsDay);

// At most three reads: the rest of a day, any complete days and the start of the last day.
// Only the bounded set of returned rows needs to be put into display order.
public sealed class LedgerWindow
{
    private readonly LedgerIndex index;
    private readonly LedgerDay[] days;
    private readonly LedgerFilter filter;
    private readonly DateOnly today;
    private readonly string query;
    private readonly long revision;
    private readonly int offset;
    private readonly int count;
    private readonly string? anchor;

    public static LedgerWindow? TryCreate(LedgerIndex index, PortfolioSummaryView view, LedgerFilter filter,
        DateOnly today, string? cursor) =>
        LedgerIndex.Supports(filter) && index.Covers(view.OwnerId, view.Revision, view.TransactionCount)
            ? new LedgerWindow(index, view, filter, today, cursor) : null;

    private LedgerWindow(LedgerIndex index, PortfolioSummaryView view, LedgerFilter filter, DateOnly today, string? cursor)
    {
        this.index = index;
        this.filter = filter;
        this.today = today;
        revision = view.Revision;
        query = index.QueryId(view.OwnerId, revision, view.ImportEpoch, view.PublishedAt, filter, today);
        days = index.Days.Where(d => (filter.From == null || string.CompareOrdinal(d.Date, filter.From) >= 0) &&
            (filter.To == null || string.CompareOrdinal(d.Date, filter.To) <= 0)).ToArray();
        count = days.Sum(d => d.Count);
        (offset, anchor) = index.Resume(cursor, query, filter.Size, count);
    }

    public IEnumerable<LedgerRange> Ranges()
    {
        int skip = offset, left = filter.Size;
        LedgerRange? whole = null;
        foreach (var day in days)
        {
            if (left == 0) break;
            if (skip >= day.Count) { skip -= day.Count; continue; }
            int remaining = day.Count - skip;
            int take = Math.Min(remaining, left);
            if (skip == 0 && take == day.Count)
                whole = new(day.Date, whole?.To ?? day.Date, (whole?.Take ?? 0) + take, null, true);
            else
            {
                if (whole != null) { yield return whole; whole = null; }
                yield return new(day.Date, day.Date, take, skip > 0 ? anchor : null, take == remaining);
            }
            skip = 0;
            left -= take;
        }
        if (whole != null) yield return whole;
    }

    public LedgerPage Complete(IReadOnlyList<LedgerRow> results)
    {
        var rows = results.OrderByDescending(x => x.Date, StringComparer.Ordinal)
            .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        if (rows.Length != Math.Min(filter.Size, count - offset) ||
            rows.DistinctBy(x => x.Id).Count() != rows.Length)
            throw new PortfolioConflictException("Quantidade inválida na página do extrato.");

        int skip = offset, position = 0;
        foreach (var day in days)
        {
            if (position == rows.Length) break;
            if (skip >= day.Count) { skip -= day.Count; continue; }
            int take = Math.Min(day.Count - skip, rows.Length - position);
            var part = rows.AsSpan(position, take);
            decimal sum = 0;
            foreach (var row in part)
            {
                if (row.Date != day.Date || !LedgerIndex.SafeId(row.Id) || row.AmountBrl == null ||
                    skip > 0 && string.CompareOrdinal(row.Id, anchor) <= 0)
                    throw new PortfolioConflictException("Ordem inválida no extrato.");
                sum += row.AmountBrl.Value;
            }
            if (take == day.Count && sum != day.Amount)
                throw new PortfolioConflictException("Total diário divergente no extrato.");
            position += take;
            skip = 0;
        }
        var groups = days.GroupBy(d => d.Date[..7]).ToDictionary(g => g.Key,
            g => new LedgerMonth(g.Key, g.Sum(d => d.Count), g.Sum(d => d.Amount)));
        var start = index.Days.LastOrDefault()?.Date;
        var months = LedgerQuery.Calendar(filter, start, today, days.FirstOrDefault()?.Date, true, groups);
        var next = offset + rows.Length;
        return new(revision, query, "BRL", start, true, count, count, count - rows.Length,
            days.Sum(d => d.Amount), 0, months, rows, next < count ? index.Cursor(query, next, rows[^1].Id) : null);
    }
}
