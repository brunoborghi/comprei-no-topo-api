using System.Globalization;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record LedgerDay(string Date, int Count, decimal Amount);
public sealed record LedgerIndex(string Fingerprint, LedgerDay[] Days, string Checksum)
{
    public const int MaxRows = 20000;
    public static bool IsPaged(string? value) => value?.StartsWith("p1.", StringComparison.Ordinal) == true;
    public static bool Supports(LedgerFilter filter) => filter is
        { Valid: true, View: "transactions", Status: null, AssetClass: null, Source: null, Instrument: null, Q: null };

    private static bool ValidDate(string date) => DateOnly.TryParseExact(date, "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 1900 and <= 2200;

    // UTF-8 and ordinal sorting agree for these IDs. Unproven legacy formats stay on the full path.
    internal static bool SafeId(string id) => id.Length is > 0 and <= 256 && id is not ("." or "..") &&
        id.All(c => char.IsAscii(c) && !char.IsControl(c) && c != '/');

    public static LedgerIndex? Create(string owner, long revision, IEnumerable<PortfolioTransaction> transactions)
    {
        var rows = new List<LedgerRow>();
        foreach (var tx in transactions)
        {
            if (tx.OwnerId != owner || rows.Count == MaxRows || !ValidDate(tx.Date) || !SafeId(tx.Id) ||
                !double.IsFinite(tx.TotalBrl) || Math.Abs(tx.TotalBrl) > 1e12) return null;
            var row = LedgerQuery.TransactionRow(tx);
            // Bound the scale so regrouping a sum by day is exact for the maximum supported book.
            if (decimal.Round(row.AmountBrl!.Value, 10) != row.AmountBrl) return null;
            rows.Add(row);
        }
        var days = rows.GroupBy(r => r.Date).OrderByDescending(g => g.Key, StringComparer.Ordinal)
            .Select(g => new LedgerDay(g.Key, g.Count(), g.Sum(r => r.AmountBrl!.Value))).ToArray();
        if (days.Length > 1024) return null;
        var fingerprint = LedgerQuery.Tag(rows.OrderBy(r => r.Id, StringComparer.Ordinal));
        return new(fingerprint, days, LedgerQuery.Tag(new { owner, revision, fingerprint, days }));
    }

    public bool Covers(string owner, long revision, int count) =>
        count is >= 0 and <= MaxRows && Days is { Length: <= 1024 } && Fingerprint is { Length: 64 } &&
        Days.All(d => d != null && ValidDate(d.Date) && d.Count is > 0 and <= MaxRows) &&
        Days.Sum(d => d.Count) == count &&
        Days.Zip(Days.Skip(1)).All(pair => string.CompareOrdinal(pair.First.Date, pair.Second.Date) > 0) &&
        Checksum == LedgerQuery.Tag(new { owner, revision, fingerprint = Fingerprint, days = Days });

    public string QueryId(string owner, long revision, long epoch, DateTimeOffset publication, LedgerFilter filter, DateOnly today)
        => "p1." + LedgerQuery.Tag(new { owner, revision, epoch, publication.UtcTicks, filter, today, Checksum });

    internal static string ExportId(PortfolioSnapshot snapshot, DateOnly today, LedgerFilter filter)
    {
        if (!Supports(filter) || snapshot.Coverage is not { Status: "current", LastProjectionAt: { } stamp } c ||
            Create(snapshot.OwnerId, c.Revision, snapshot.Transactions) is not { } index) throw new LedgerRestartException();
        return index.QueryId(snapshot.OwnerId, c.Revision, c.ImportEpoch, stamp, filter, today);
    }

    internal string Cursor(string query, int offset, string anchor) =>
        $"p1.{offset}.{Convert.ToHexString(Encoding.ASCII.GetBytes(anchor))}." +
        LedgerQuery.Tag(new { query, offset, anchor, Fingerprint });

    internal (int Offset, string? Anchor) Resume(string? cursor, string query, int size, int count)
    {
        if (cursor == null) return (0, null);
        if (cursor.Length > 600 || cursor.Split('.') is not ["p1", var raw, var encoded, _] ||
            !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset <= 0 || offset >= count || offset % size != 0) throw new LedgerRestartException();
        string anchor;
        try { anchor = Encoding.ASCII.GetString(Convert.FromHexString(encoded)); }
        catch (FormatException) { throw new LedgerRestartException(); }
        if (!SafeId(anchor) || cursor != Cursor(query, offset, anchor)) throw new LedgerRestartException();
        return (offset, anchor);
    }
}
