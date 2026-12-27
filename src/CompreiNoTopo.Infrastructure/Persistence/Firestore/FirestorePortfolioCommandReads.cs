using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    // The SDK does not return the commit stamp from RunTransactionAsync. Read
    // the revision once, after success. A racing writer, a transfer or a failed
    // read leaves the new revision cold. No financial write is retried here.
    private async Task RememberPublicationAsync(Book previous, string? deleteId, int assetCount,
        PortfolioConsolidatedSummary summary, CancellationToken ct)
    {
        var blocks = Layout(previous.State);
        var source = previous.Groups["transactions"];
        var count = previous.TransactionCount - (deleteId == null ? 0 : 1);
        if (count is <= 0 or > 20000 || ct.IsCancellationRequested) return;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var revisionRef = previous.State.Reference;
            DocumentSnapshot state;
            DocumentSnapshot? replacement = null;
            if (blocks != null && deleteId != null)
            {
                // The upper ID stays fixed even if its own row was deleted.
                // Read the physical survivor and revision in a single BatchGet.
                var changed = source.Single(d => blocks.Contains(d, deleteId));
                var proof = await revisionRef.Database.GetAllSnapshotsAsync(
                    [revisionRef, changed.Reference], budget.Token);
                state = proof[0];
                replacement = proof[1];
                if (!replacement.Reference.Equals(changed.Reference)) return;
            }
            else state = await revisionRef.GetSnapshotAsync(budget.Token);

            if (!state.Exists || state.ContainsField("transfer") || state.UpdateTime is not { } stamp ||
                stamp.CompareTo(previous.State.UpdateTime!.Value) <= 0 ||
                !state.TryGetValue<bool>("reset", out var reset) || reset ||
                !state.TryGetValue<string>("ownerId", out var owner) || owner != previous.Profile.Id ||
                !state.TryGetValue<long>("revision", out var revision) || revision != previous.Revision + 1 ||
                !state.TryGetValue<long>("importEpoch", out var epoch) || epoch != ImportEpoch(previous) ||
                !state.TryGetValue<long>("transactions", out var rows) || rows != count ||
                !state.TryGetValue<long>("assets", out var assets) || assets != assetCount) return;

            IReadOnlyList<DocumentSnapshot> verified = source;
            if (replacement != null)
            {
                // A missing block is valid only if the transaction removed its last member.
                // Require the same publication stamp and exact siblings before caching.
                var original = source.Single(d => d.Reference.Equals(replacement.Reference));
                var expected = blocks!.Expand([original], owner).Where(row => row.Id != deleteId).ToArray();
                if (replacement.Exists)
                {
                    if (replacement.UpdateTime != stamp ||
                        !blocks.Expand([replacement], owner).SequenceEqual(expected)) return;
                    verified = source.Select(d => d == original ? replacement : d).ToArray();
                }
                else
                {
                    if (expected.Length != 0) return;
                    verified = source.Where(d => d != original).ToArray();
                }
            }
            else if (deleteId != null) verified = source.Where(d => d.Id != deleteId).ToArray();

            // Find still requires the exact stamp and all current summary fields on every future read.
            var view = new PortfolioSummaryView(owner, revision, epoch, count, assetCount,
                summary.TotalBalanceBrl, summary.TotalInvestedBrl, summary.TotalProfitBrl,
                summary.TotalProfitPct, stamp.ToDateTimeOffset());
            openingCache.Remember(state, verified, view);
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or InvalidOperationException
            or ArgumentException or PortfolioConflictException or OverflowException)
        {
            // A cache miss must never turn a confirmed publication into a failed command.
        }
    }
}
