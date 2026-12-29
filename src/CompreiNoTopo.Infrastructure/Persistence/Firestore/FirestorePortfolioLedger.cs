using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository : ITransactionPageReader
{
    private readonly bool useLedgerPaging;
    private const int MaxLedgerBytes = 64 * 1024;

    // Use the documents already checked inside the publication transaction.
    // The revision is replaced on every commit, so an ineligible book cannot inherit a stale index.
    private static string? EncodeLedgerDays(Book book, long revision, int expected, IReadOnlyList<PortfolioTransaction>? additions,
        string? deleteId, IReadOnlyCollection<string>? removals = null)
    {
        if (removals is { Count: > 0 })
        {
            // A swap of several rows applies only to an expanded book or to one document per row.
            var gone = removals.ToHashSet(StringComparer.Ordinal);
            var kept = book.Expanded?.Where(t => !gone.Contains(t.Id)).ToList();
            if (kept == null)
            {
                kept = [];
                foreach (var doc in book.Groups["transactions"].Where(d => !gone.Contains(d.Id)))
                {
                    if (!doc.TryGetValue<string>("ownerId", out var holder) || holder != book.Profile.Id ||
                        MapTransaction(doc, holder) is not { } row) return null;
                    kept.Add(row);
                }
            }
            kept.AddRange(additions ?? []);
            if (kept.Count != expected || LedgerIndex.Create(book.Profile.Id, revision, kept) is not { } swapped) return null;
            var text = JsonSerializer.Serialize(swapped);
            return text.Length <= MaxLedgerBytes ? text : null;
        }
        var rows = new List<PortfolioTransaction>(expected);
        if (book.Expanded != null)
            rows.AddRange(book.Expanded.Where(t => t.Id != deleteId));
        else
        {
            foreach (var doc in book.Groups["transactions"])
            {
                if (doc.Id == deleteId) continue;
                if (doc.ToDictionary().GetValueOrDefault("date") is not string ||
                    !doc.TryGetValue<string>("ownerId", out var owner) || owner != book.Profile.Id ||
                    MapTransaction(doc, owner) is not { } row) return null;
                rows.Add(row);
            }
        }
        foreach (var row in additions ?? [])
        {
            if (row.Ticker != null && string.IsNullOrWhiteSpace(row.Ticker) ||
                row.CustomProductId != null && string.IsNullOrWhiteSpace(row.CustomProductId)) return null;
            rows.Add(row);
        }
        if (rows.Count != expected || LedgerIndex.Create(book.Profile.Id, revision, rows) is not { } index) return null;
        var json = JsonSerializer.Serialize(index);
        return json.Length <= MaxLedgerBytes ? json : null; // Only ASCII dates, decimals and hashes.
    }

    private static LedgerIndex? DecodeLedgerDays(DocumentSnapshot state)
    {
        if (!state.Exists || state.ToDictionary().GetValueOrDefault("ledgerDaysV1") is not string json ||
            json.Length > MaxLedgerBytes) return null;
        try { return JsonSerializer.Deserialize<LedgerIndex>(json); }
        catch (JsonException) { return null; }
    }

    public async Task<LedgerPage?> ReadPageAsync(string ownerId, DateOnly today, LedgerFilter filter,
        string? cursor, CancellationToken ct)
    {
        if (!useLedgerPaging || !LedgerIndex.Supports(filter)) return null;
        var db = database();
        var user = UserDoc(db, ownerId);
        try
        {
            return await db.RunTransactionAsync<LedgerPage?>(async tx =>
            {
                var (state, summary) = await ReadProjectionAsync(tx, user, ct);
                if (DecodeLedgerDays(state) is not { } index || openingCache.Suspended(state) ||
                    state.ContainsField("transfer")) return null;
                var history = await ReadHistoryAsync(tx, user, summary, ct);
                if (CurrentSummary(ownerId, state, summary, history) is not { } view ||
                    LedgerWindow.TryCreate(index, view, filter, today, cursor) is not { } window) return null;
                ValidateHistory(summary, history);
                var blocks = Layout(state);
                var collection = user.Collection("transactions");
                var result = new List<LedgerRow>(filter.Size);
                try
                {
                    foreach (var range in window.Ranges())
                    {
                        // Ascending date and document ID use a single ordering for both ends.
                        // Whole days can then be reversed without reversing the IDs within each day.
                        var query = collection.WhereGreaterThanOrEqualTo("date", range.From)
                            .WhereLessThanOrEqualTo("date", range.To)
                            .OrderBy("date").OrderBy(FieldPath.DocumentId);
                        if (range.After != null)
                            query = query.StartAfter(range.From, collection.Document(range.After));
                        if (blocks != null)
                        {
                            var rows = await blocks.ReadRangeAsync(tx, query, state, ownerId, range, ct);
                            if (rows.Count != range.Take + (range.EndsDay ? 0 : 1)) throw InvalidView();
                            result.AddRange(rows.Take(range.Take).Select(LedgerQuery.TransactionRow));
                            continue;
                        }
                        var page = await tx.GetSnapshotAsync(query.Limit(range.Take + 1), ct);
                        if (page.Count != range.Take + (range.EndsDay ? 0 : 1)) throw InvalidView();
                        for (int i = 0; i < page.Count; i++)
                        {
                            var doc = page.Documents[i];
                            if (doc.UpdateTime!.Value.CompareTo(state.UpdateTime!.Value) > 0 ||
                                !doc.TryGetValue<string>("ownerId", out var owner) || owner != ownerId ||
                                MapTransaction(doc, owner) is not { } row) throw InvalidView();
                            if (i < range.Take)
                                result.Add(LedgerQuery.TransactionRow(row));
                        }
                    }
                    return window.Complete(result);
                }
                catch (PortfolioConflictException)
                {
                    openingCache.Suspend(state);
                    return null;
                }
            }, cancellationToken: ct);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.FailedPrecondition)
        {
            // A deployment without the date index must not return an incomplete page.
            return null;
        }
    }
}
