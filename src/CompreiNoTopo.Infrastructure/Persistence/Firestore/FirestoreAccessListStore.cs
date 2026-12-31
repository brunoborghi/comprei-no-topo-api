using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Auth;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

internal sealed class FirestoreAccessListStore(FirestoreDbFactory factory) : IAccessListStore
{
    public bool IsConfigured => factory.IsConfigured;

    private static DocumentReference Document(FirestoreDb db) => db.Collection("system").Document("access");

    public Task<StoredAccess> ReadAsync(CancellationToken ct) => Guard(async db =>
    {
        var found = await Document(db).GetSnapshotAsync(ct);
        return Parse(found.Exists ? found.ToDictionary() : null);
    });

    public Task<StoredAccess?> SaveAsync(StoredAccess next, CancellationToken ct) => Guard(db =>
        db.RunContendedAsync(async tx =>
        {
            var document = Document(db);
            var found = await tx.GetSnapshotAsync(document, ct);
            if (Parse(found.Exists ? found.ToDictionary() : null).Revision != next.Revision - 1) return null;
            tx.Set(document, new Dictionary<string, object?>
            {
                ["revision"] = next.Revision,
                ["allowed"] = next.Allowed.ToArray(),
                ["admins"] = next.Admins.ToArray(),
                ["updatedBy"] = next.UpdatedBy,
                ["updatedAt"] = next.UpdatedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null
            });
            return next;
        }, ct));

    /// What is not in the expected form gives access to nobody.
    internal static StoredAccess Parse(IReadOnlyDictionary<string, object>? data) => data is null ? StoredAccess.Empty : new(
        data.GetValueOrDefault("revision") is long revision and >= 0 and <= int.MaxValue ? (int)revision : 0,
        Emails(data.GetValueOrDefault("allowed")), Emails(data.GetValueOrDefault("admins")), data.GetValueOrDefault("updatedBy") as string,
        data.GetValueOrDefault("updatedAt") is Timestamp at ? at.ToDateTimeOffset() : null);

    private static string[] Emails(object? value) =>
        [.. (value as List<object> ?? []).Select(e => AccessEmail.Read(e as string)).OfType<string>().Distinct(StringComparer.Ordinal)];

    private async Task<T> Guard<T>(Func<FirestoreDb, Task<T>> action)
    {
        try { return await action(factory.GetRequiredDb()); }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("As listas de acesso não puderam ser lidas ou gravadas. Tente novamente em instantes.");
        }
    }
}
