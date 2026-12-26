using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public static class JobDocuments
{
    public static Task SaveAsync(DocumentSnapshot prior, Dictionary<string, object> values,
        JobPublication publication, CancellationToken ct)
    {
        var db = prior.Reference.Database;
        return db.RunTransactionAsync(async tx =>
        {
            if (!await JobReservations.StageAsync(tx, db, publication, ct)) return;
            if (prior.Exists)
                tx.Update(prior.Reference, values, Precondition.LastUpdated(prior.UpdateTime!.Value));
            else tx.Create(prior.Reference, values);
        }, cancellationToken: ct);
    }
}
