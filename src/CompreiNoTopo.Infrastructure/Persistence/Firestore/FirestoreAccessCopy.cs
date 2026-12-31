using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Auth;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// system/access in the database of the app: only revision and allowed, which is what tools/firestore/named.rules reads.
internal sealed class FirestoreAccessCopy(Func<FirestoreDb> database) : IAccessCopy
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    public Task WithdrawAsync(StoredAccess next, CancellationToken ct) =>
        WriteAsync(next.Revision, kept => [.. kept.Intersect(next.Allowed, StringComparer.Ordinal)], ct);

    public Task PublishAsync(StoredAccess stored, CancellationToken ct) => WriteAsync(stored.Revision, _ => [.. stored.Allowed], ct);

    private async Task WriteAsync(int revision, Func<IReadOnlyList<string>, string[]> change, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            await database().RunContendedAsync(async tx =>
            {
                var document = tx.Database.Collection("system").Document("access");
                var found = await tx.GetSnapshotAsync(document, limit.Token);
                var current = FirestoreAccessListStore.Parse(found.Exists ? found.ToDictionary() : null);
                // A late write of an older list would let somebody back in.
                if (current.Revision > revision) return;
                var allowed = change(current.Allowed);
                if (current.Revision == revision && current.Allowed.SequenceEqual(allowed, StringComparer.Ordinal)) return;
                tx.Set(document, new Dictionary<string, object> { ["revision"] = revision, ["allowed"] = allowed });
            }, limit.Token);
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            throw new FirestoreUnavailableException("O acesso direto ao banco do app não pôde ser atualizado. Tente novamente em instantes.");
        }
    }
}
