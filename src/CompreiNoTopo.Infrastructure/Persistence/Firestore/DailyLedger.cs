using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

// Each document covers a single day up to its physical ID. An upper
// boundary may survive its own row's deletion, preserving live cursors.
internal class DailyLedger(bool optimized = true)
{
    internal const int Capacity = 16;
    public bool ReuseAfterDelete => optimized;

    internal const int Limit = 64 * 1024;
    internal static readonly DailyLedger Current = new();
    internal sealed record Item(string Id, Dictionary<string, object> Data);
    internal sealed record Block(string Id, Dictionary<string, object> Data, int Weight);

    // Store real transaction IDs as map keys. Ordering must agree with the
    // logical cursor (ASCII, ordinal) and with Firestore document names.
    internal static bool Safe(string id) => id.Length is > 0 and <= 256 && id is not ("." or "..") &&
        !(id.StartsWith("__", StringComparison.Ordinal) && id.EndsWith("__", StringComparison.Ordinal)) &&
        id.All(c => char.IsAscii(c) && !char.IsControl(c) && c != '/');

    internal static string Day(Item row, string owner)
    {
        if (!Safe(row.Id) || !Equals(row.Data.GetValueOrDefault("ownerId"), owner) ||
            row.Data.GetValueOrDefault("date") is not string day ||
            !DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _) ||
            FirestorePortfolioRepository.MapTransaction(row.Id, row.Data, owner) == null) throw Invalid();
        return day;
    }

    internal static IEnumerable<Block> Pack(string owner, IEnumerable<Item> items)
    {
        foreach (var day in items.GroupBy(item => Day(item, owner), StringComparer.Ordinal))
        {
            // Conservative budget includes document path and envelope. Measure
            // typed values, including unknown fields retained during conversion.
            var overhead = 2048 + System.Text.Encoding.UTF8.GetByteCount(owner) * 2;
            var weight = overhead;
            var members = new Dictionary<string, object>(StringComparer.Ordinal);
            Block Finish() => new(members.Keys.Last(), new()
            {
                ["ownerId"] = owner,
                ["date"] = day.Key,
                ["rows"] = members
            }, weight);
            foreach (var item in day.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                var size = FirestorePortfolioRepository.RowWeight(item.Data) + item.Id.Length + 32;
                if (overhead + size > Limit) throw new PortfolioConflictException(
                    "Lançamento acima do limite de um bloco. Nenhum dado foi substituído.");
                if (members.Count == Capacity || weight + size > Limit)
                {
                    yield return Finish();
                    members = new(StringComparer.Ordinal);
                    weight = overhead;
                }
                if (!members.TryAdd(item.Id, item.Data)) throw Invalid();
                weight += size;
            }
            if (members.Count != 0) yield return Finish();
        }
    }

    internal static IEnumerable<Item> Unpack(DocumentSnapshot doc) =>
        Members(doc).Select(x => new Item(x.Key, x.Value as Dictionary<string, object> ?? throw Invalid()));

    // Repack only intervals receiving new IDs. An unchanged day never moves.
    internal static void Insert(Transaction tx, CollectionReference ledger, List<DocumentSnapshot> docs,
        List<PortfolioTransaction> previous, IReadOnlyList<PortfolioTransaction> additions)
    {
        var used = previous.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var boundaries = docs.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var owner = ledger.Parent.Id;
        var changes = new List<(DocumentSnapshot? Source, Block[] Parts)>();
        var byDate = docs.ToLookup(d => d.GetValue<string>("date"), StringComparer.Ordinal);
        foreach (var day in additions.GroupBy(row => row.Date))
        {
            var old = byDate[day.Key].ToArray();
            var buckets = new Dictionary<int, List<Item>>();
            int cursor = 0;
            foreach (var row in day.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                if (!used.Add(row.Id) || boundaries.TryGetValue(row.Id, out var occupied) &&
                    occupied.GetValue<string>("date") != row.Date) throw Invalid();
                while (cursor < old.Length && string.CompareOrdinal(old[cursor].Id, row.Id) < 0) cursor++;
                var index = cursor;
                if (index > 0 && index == old.Length && Members(old[^1]).Count < Capacity) index--;
                if (!buckets.TryGetValue(index, out var bucket)) buckets[index] = bucket = [];
                bucket.Add(new(row.Id, FirestorePortfolioRepository.ToFirestoreTransaction(row, owner)));
            }
            foreach (var (index, rows) in buckets)
            {
                var source = index == old.Length ? null : old[index];
                if (source != null) rows.AddRange(Unpack(source));
                changes.Add((source, Pack(owner, rows).ToArray()));
            }
        }
        foreach (var (source, parts) in changes)
        {
            if (source != null && !parts.Any(p => p.Id == source.Id)) tx.Delete(source.Reference);
            foreach (var part in parts)
            {
                var target = ledger.Document(part.Id);
                if (source?.Id == part.Id) tx.Set(target, part.Data);
                else tx.Create(target, part.Data);
            }
        }
    }

    // Removes and adds in one pass. Each affected day is rebuilt from what was
    // read, so a row removed from a block is never written back with a new one.
    internal static void Replace(Transaction tx, CollectionReference ledger, List<DocumentSnapshot> docs,
        List<PortfolioTransaction> previous, IReadOnlyCollection<string> removals,
        IReadOnlyList<PortfolioTransaction> additions, Func<PortfolioTransaction, Dictionary<string, object>> encode)
    {
        var owner = ledger.Parent.Id;
        var gone = removals.ToHashSet(StringComparer.Ordinal);
        var used = previous.Select(r => r.Id).Where(id => !gone.Contains(id)).ToHashSet(StringComparer.Ordinal);
        if (used.Count != previous.Count - gone.Count || additions.Any(row => !used.Add(row.Id))) throw Invalid();
        var byDate = docs.ToLookup(d => d.GetValue<string>("date"), StringComparer.Ordinal);
        var added = additions.ToLookup(row => row.Date, StringComparer.Ordinal);
        var days = previous.Where(r => gone.Contains(r.Id)).Select(r => r.Date).Concat(additions.Select(r => r.Date))
            .ToHashSet(StringComparer.Ordinal);
        // The affected days give their names back before any is taken: a row that names its block may
        // change day and name the new one. Each document is then written once.
        var stored = docs.ToLookup(d => days.Contains(d.GetValue<string>("date")), d => d.Id);
        var taken = stored[false].ToHashSet(StringComparer.Ordinal);
        var written = new List<Block>();
        foreach (var day in days)
        {
            var old = byDate[day].ToArray();
            var rows = old.SelectMany(Unpack).Where(item => !gone.Contains(item.Id))
                .Concat(added[day].Select(row => new Item(row.Id, encode(row))))
                .ToList();
            foreach (var part in Pack(owner, rows))
            {
                // A block is named after its last row. Another day must not hold that name.
                if (!taken.Add(part.Id)) throw Invalid();
                written.Add(part);
            }
        }
        foreach (var id in stored[true].Where(id => !taken.Contains(id))) tx.Delete(ledger.Document(id));
        var current = stored[true].ToHashSet(StringComparer.Ordinal);
        foreach (var part in written)
            if (current.Contains(part.Id)) tx.Set(ledger.Document(part.Id), part.Data);
            else tx.Create(ledger.Document(part.Id), part.Data);
    }

    private static PortfolioConflictException Invalid() => new("Bloco de lançamentos inválido.");

    private static Dictionary<string, object> Members(DocumentSnapshot doc) =>
        doc.ToDictionary().GetValueOrDefault("rows") is Dictionary<string, object> rows &&
        rows.Count is > 0 and <= Capacity ? rows : throw Invalid();

    public List<PortfolioTransaction> Expand(IReadOnlyList<DocumentSnapshot> docs, string owner)
    {
        var rows = new List<PortfolioTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var upper = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var doc in docs)
        {
            if (!Safe(doc.Id) || doc.ToDictionary().Count != 3 || !doc.TryGetValue<string>("ownerId", out var holder) || holder != owner ||
                !doc.TryGetValue<string>("date", out var date) ||
                !DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _)) throw Invalid();
            foreach (var (id, value) in Members(doc))
            {
                if (value is not Dictionary<string, object> fields || !seen.Add(id) ||
                    !Safe(id) ||
                    string.CompareOrdinal(id, doc.Id) > 0 ||
                    upper.TryGetValue(date, out var previous) && string.CompareOrdinal(id, previous) <= 0 ||
                    !Equals(fields.GetValueOrDefault("ownerId"), owner) ||
                    !Equals(fields.GetValueOrDefault("date"), date) ||
                    FirestorePortfolioRepository.MapTransaction(id, fields, owner) is not { } row) throw Invalid();
                rows.Add(row);
            }
            upper[date] = doc.Id;
        }
        rows.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return rows;
    }

    public bool Contains(DocumentSnapshot doc, string id) => doc.ContainsField(new FieldPath("rows", id));

    public void Delete(Transaction tx, IReadOnlyList<DocumentSnapshot> docs, string id)
    {
        var doc = docs.Single(d => Contains(d, id));
        if (Members(doc).Count == 1) tx.Delete(doc.Reference);
        else tx.Update(doc.Reference, new Dictionary<FieldPath, object> { [new("rows", id)] = FieldValue.Delete });
    }

    public async Task<IReadOnlyList<PortfolioTransaction>> ReadRangeAsync(Transaction tx, Query query,
        DocumentSnapshot state, string owner, LedgerRange range, CancellationToken ct)
    {
        // StartAfter(date, logical ID) also returns the enclosing block when
        // resuming inside it. The sentinel must be a row, not just another block.
        var docs = new List<DocumentSnapshot>();
        while (true)
        {
            // The date bounds already isolate complete days. Even one row per
            // block fits in Take documents, plus one probe for excess data.
            // A partial day can be arbitrarily long: keep its small batches.
            var batchSize = optimized && range.EndsDay ? range.Take + 1 : range.Take / Capacity + 1;
            var limit = Math.Min(range.Take + 2 - docs.Count, batchSize);
            if (limit <= 0) throw Invalid();
            var page = await tx.GetSnapshotAsync(query.Limit(limit), ct);
            if (page.Documents.Any(d => d.UpdateTime!.Value.CompareTo(state.UpdateTime!.Value) > 0)) throw Invalid();
            docs.AddRange(page.Documents);
            var rows = Expand(docs, owner)
                .Where(r => range.After == null || string.CompareOrdinal(r.Id, range.After) > 0)
                .Take(range.Take + 1).ToArray();
            if (rows.Length > range.Take || page.Count < limit) return rows;
            query = query.StartAfter(page.Documents[^1]);
        }
    }
}
