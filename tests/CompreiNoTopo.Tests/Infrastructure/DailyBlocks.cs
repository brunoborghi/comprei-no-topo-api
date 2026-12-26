using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Tests.Infrastructure;

// Experimental layout for synthetic data only. A block ends at its original
// largest ID. Deleting that row does not move the remaining rows across cursors.
internal sealed class DailyBlocks(bool optimized = true) : FirestorePortfolioRepository.ITransactionBlocks
{
    internal const int Capacity = 16;
    public bool ReuseAfterDelete => optimized;

    internal async Task SeedAsync(DocumentReference user, int count, Func<int, string> date, CancellationToken ct,
        Func<int, object>? createRow = null)
    {
        var blocks = Enumerable.Range(0, count).GroupBy(date).SelectMany(day => day.Chunk(Capacity));
        foreach (var batch in blocks.Chunk(250))
        {
            var pending = user.Database.StartBatch();
            foreach (var block in batch)
            {
                var rows = block.ToDictionary(n => $"t{n:D6}", n => createRow?.Invoke(n) ?? new
                {
                    ownerId = user.Id, date = date(n), type = "Compra",
                    ticker = "TEST3", assetClass = "Ações BR", quantity = 1, unitPrice = 10, totalBrl = 10
                });
                pending.Create(user.Collection("transactions").Document($"t{block[^1]:D6}"),
                    new { ownerId = user.Id, date = date(block[0]), rows });
            }
            await pending.CommitAsync(ct);
        }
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
            if (!doc.TryGetValue<string>("ownerId", out var holder) || holder != owner ||
                !doc.TryGetValue<string>("date", out var date)) throw Invalid();
            foreach (var (id, value) in Members(doc))
            {
                if (value is not Dictionary<string, object> fields || !seen.Add(id) ||
                    id.Length != 7 || id[0] != 't' || !id.Skip(1).All(char.IsAsciiDigit) ||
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
