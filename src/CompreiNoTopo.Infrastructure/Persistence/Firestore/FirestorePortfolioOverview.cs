using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository : IPortfolioOverview
{
    private readonly bool useOpeningCache = true;
    private readonly OpeningCache openingCache = new();

    // Only immutable server snapshots. No mutable DTO, access decision, profile or alert is reused.
    // Each replica can discard everything without affecting the authoritative financial store.
    private sealed class OpeningCache
    {
        private readonly MemoryCache entries = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
        private sealed record Verified(PortfolioSummaryView View, DocumentSnapshot[] Rows);
        private static readonly object Blocked = new();
        private readonly object gate = new();
        private static object Key(DocumentSnapshot state) => (state.Reference, state.UpdateTime);

        // Replace the rows themselves when an authoritative read detects an unversioned edit.
        // A concurrent opening must not repopulate the blocked revision.
        public bool Suspended(DocumentSnapshot state) => ReferenceEquals(entries.Get(Key(state)), Blocked);

        public void Suspend(DocumentSnapshot state)
        {
            if (!state.Exists) return;
            lock (gate)
                entries.Set(Key(state), Blocked, new MemoryCacheEntryOptions()
                    .SetSize(256).SetPriority(CacheItemPriority.High));
        }

        public DocumentSnapshot[]? Find(DocumentSnapshot state, PortfolioSummaryView view) =>
            entries.Get(Key(state)) is Verified saved && saved.View == view ? saved.Rows : null;

        public void Remember(Book book, PortfolioSummaryView view) =>
            Remember(book.State, book.Groups["transactions"], view);

        public void Remember(DocumentSnapshot state, IReadOnlyList<DocumentSnapshot> docs, PortfolioSummaryView view)
        {
            if (docs.Count is 0 or > 20000 || Suspended(state) || Find(state, view) != null) return;
            long weight = 0;
            try
            {
                foreach (var doc in docs)
                {
                    weight += 512L + doc.Id.Length * 2 + Bytes(doc.ToDictionary()).Length;
                    if (weight > 24 * 1024 * 1024) return;
                }
            }
            catch (PortfolioConflictException) { return; }
            lock (gate)
            {
                if (Suspended(state)) return;
                entries.Set(Key(state), new Verified(view, docs.ToArray()), new MemoryCacheEntryOptions()
                    .SetSize(weight).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
            }
        }
    }

    private static async Task<DocumentSnapshot?> ReadHistoryAsync(Transaction tx, DocumentReference user,
        DocumentSnapshot summary, CancellationToken ct)
    {
        DocumentSnapshot? history = null;
        if (summary.Exists && summary.TryGetValue<bool>("separateReturns", out var separate) && separate)
        {
            history = await tx.GetSnapshotAsync(user.Collection("consolidated").Document("returns"), ct);
            if (!history.Exists || !history.TryGetValue<string>("ownerId", out var ownerId) || ownerId != user.Id ||
                !history.ContainsField("returnsV1"))
                throw new PortfolioConflictException("Histórico ausente ou inválido.");
        }
        return history;
    }

    private static PortfolioConflictException InvalidView() =>
        new("Projeção indisponível ou alterada. Atualize a carteira.");

    private PortfolioSummaryView? CurrentSummary(string owner, DocumentSnapshot state,
        DocumentSnapshot summary, DocumentSnapshot? history)
    {
        if (!state.Exists || !summary.Exists || state.ContainsField("transfer") ||
            !state.TryGetValue<string>("ownerId", out var uid) || uid != owner ||
            !summary.TryGetValue<string>("ownerId", out var subject) || subject != owner ||
            !state.TryGetValue<long>("revision", out var revision) || revision < 1 ||
            !state.TryGetValue<long>("transactions", out var count) || count is < 0 or > int.MaxValue ||
            !state.TryGetValue<long>("assets", out var assets) || assets is < 0 or > int.MaxValue ||
            state.TryGetValue<bool>("reset", out var reset) && reset ||
            !summary.TryGetValue<long>("projectionRevision", out var projected) || projected != revision ||
            state.UpdateTime is not { } stamp || summary.UpdateTime != stamp ||
            history != null && (history.UpdateTime != stamp ||
                !history.TryGetValue<long>("projectionRevision", out var rev) || rev != revision))
            return null;
        _ = Layout(state);
        var epoch = state.TryGetValue<long>("importEpoch", out var stored) ? stored : 0;
        var fields = summary.ToDictionary();
        var release = fields.GetValueOrDefault("dividendRelease") as string;
        if (epoch < 0 || (string.IsNullOrEmpty(release) ? null : release) != releases.Versions.Dividends ||
            !Number("totalBalanceBrl", out var balance) || !Number("totalInvestedBrl", out var invested) ||
            !Number("totalProfitBrl", out var profit) || !Number("totalProfitPct", out var percentage)) return null;
        return new(owner, revision, epoch, (int)count, (int)assets, balance, invested, profit, percentage,
            stamp.ToDateTimeOffset());

        bool Number(string field, out double value) =>
            TryToDouble(fields.GetValueOrDefault(field), out value) && double.IsFinite(value);
    }

    private async Task<(PortfolioSummaryView View, Timestamp Stamp)> ViewAsync(
        Transaction tx, DocumentReference user, CancellationToken ct)
    {
        var (state, summary) = await ReadProjectionAsync(tx, user, ct);
        if (state.Exists && (state.ContainsField("transfer") || openingCache.Suspended(state))) throw InvalidView();
        var history = await ReadHistoryAsync(tx, user, summary, ct);
        var view = CurrentSummary(user.Id, state, summary, history) ?? throw InvalidView();
        ValidateHistory(summary, history);
        return (view, state.UpdateTime!.Value);
    }

    private static void ValidateHistory(DocumentSnapshot summary, DocumentSnapshot? history)
    {
        if ((history ?? summary).ContainsField("returnsV1"))
        {
            try
            {
                if (UnpackReturns((history ?? summary).GetValue<object>("returnsV1")) == null) throw InvalidView();
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or System.Text.Json.JsonException)
            {
                throw InvalidView();
            }
        }
    }

    public Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct)
    {
        var db = database();
        return db.RunTransactionAsync(async tx =>
            (await ViewAsync(tx, UserDoc(db, owner), ct)).View, cancellationToken: ct);
    }

    public Task<PortfolioPositionPage> ReadPositionsAsync(
        string owner, long revision, int size, string? after, CancellationToken ct)
    {
        if (size is < 1 or > PageSize) throw new ArgumentOutOfRangeException(nameof(size));
        var db = database();
        var user = UserDoc(db, owner);
        return db.RunTransactionAsync(async tx =>
        {
            var (view, stamp) = await ViewAsync(tx, user, ct);
            if (revision != view.Revision) throw InvalidView();
            var assets = user.Collection("assets");
            var query = assets.OrderBy(FieldPath.DocumentId).Limit(size + 1);
            if (after != null)
            {
                var anchor = await tx.GetSnapshotAsync(assets.Document(after), ct);
                _ = Position(anchor);
                query = query.StartAfter(anchor);
            }
            var page = await tx.GetSnapshotAsync(query, ct);
            if (page.Count > view.AssetCount || after == null && page.Count != Math.Min(size + 1, view.AssetCount))
                throw InvalidView();
            var positions = page.Documents.Select(Position).ToList();
            var more = positions.Count > size;
            if (more) positions.RemoveAt(size);
            return new PortfolioPositionPage(owner, revision, view.AssetCount, positions,
                more ? positions[^1].Id : null);

            PortfolioAsset Position(DocumentSnapshot doc)
            {
                if (!doc.Exists || doc.UpdateTime!.Value.CompareTo(stamp) > 0 ||
                    !doc.TryGetValue<string>("ownerId", out var id) || id != owner)
                    throw InvalidView();
                return MapAsset(doc, owner) ?? throw InvalidView();
            }
        }, cancellationToken: ct);
    }
}
