using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    private static Dictionary<string, object?> Encode(string uid, OperationReceipt receipt) => new()
    {
        ["ownerId"] = uid,
        ["action"] = receipt.Action,
        ["status"] = receipt.Status,
        ["signature"] = receipt.Signature,
        ["transactionId"] = receipt.TransactionId,
        ["revision"] = receipt.Revision,
        ["assetCount"] = receipt.AssetCount,
        ["recordedAt"] = receipt.RecordedAt.ToString("O")
    };

    private static OperationReceipt Decode(DocumentSnapshot snapshot)
    {
        if (snapshot.GetValue<string>("ownerId") != snapshot.Reference.Parent.Parent!.Id)
            throw new PortfolioConflictException("Titular de recibo divergente.");
        return new(
        snapshot.Id, snapshot.GetValue<string>("action"), snapshot.GetValue<string>("status"),
        snapshot.GetValue<string?>("transactionId"), snapshot.GetValue<long?>("revision"),
        snapshot.GetValue<int?>("assetCount"), DateTimeOffset.Parse(snapshot.GetValue<string>("recordedAt")),
        snapshot.GetValue<string>("signature"));
    }

    public async Task<OperationReceipt?> FindOperationAsync(string uid, string id, CancellationToken ct)
    {
        var doc = await UserDoc(database(), uid).Collection("operations").Document(id).GetSnapshotAsync(ct);
        return doc.Exists ? Decode(doc) : null;
    }

    public Task<OperationReceipt> CancelOperationAsync(string uid, string id, CancellationToken ct)
    {
        var db = database();
        var reference = UserDoc(db, uid).Collection("operations").Document(id);
        return db.RunTransactionAsync(async tx =>
        {
            var current = await tx.GetSnapshotAsync(reference, ct);
            if (current.Exists) return Decode(current);
            var cancelled = new OperationReceipt(id, "cancel", "cancelled", null, null, null, DateTimeOffset.UtcNow, "");
            tx.Create(reference, Encode(uid, cancelled));
            return cancelled;
        }, cancellationToken: ct);
    }
}
