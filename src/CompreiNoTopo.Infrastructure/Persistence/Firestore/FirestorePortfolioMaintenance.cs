using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    private DocumentSnapshot? scanCursor;
    private DocumentSnapshot? partCursor;

    // One worker per host. Transactional revision and cursor checks arbitrate across hosts.
    public async Task RunMaintenanceAsync(bool recover, bool purge, Action<string> report, CancellationToken ct)
    {
        var db = database();
        var query = db.CollectionGroup("portfolioBackups").OrderBy(FieldPath.DocumentId).Limit(4);
        if (scanCursor != null) query = query.StartAfter(scanCursor);
        var page = await query.GetSnapshotAsync(ct);
        foreach (var doc in page.Documents)
        {
            scanCursor = doc;
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var user = doc.Reference.Parent.Parent;
                Check(user != null && user.Equals(UserDoc(db, user.Id)));
                var saved = ParseStatus(doc, user!.Id, maintenance: true);
                if (saved.Status is "clearing" or "restoring")
                {
                    report($"detected {saved.Status} ageMs={(doc.ReadTime.ToDateTime() - doc.UpdateTime!.Value.ToDateTime()).TotalMilliseconds:F0}");
                    if (!recover) continue;
                    var rows = await db.RunTransactionAsync(async tx =>
                    {
                        var current = await tx.GetSnapshotAsync(doc.Reference, ct);
                        Check(current.UpdateTime == doc.UpdateTime);
                        return await Verify(tx, current, saved, user.Id, ct);
                    }, cancellationToken: ct);
                    var result = await FinishTransfer(user, saved, rows, saved.Status == "restoring", ct, budget: 27);
                    report($"{result.Status} elapsedMs={started.ElapsedMilliseconds}");
                }
                else if (saved.ExpiresAt <= Now())
                {
                    report("expired");
                    if (purge) report(await PurgeBatch(doc.Reference, user, ct));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                report($"isolated {ex.GetType().Name}");
            }
        }
        if (page.Count < 4) scanCursor = null;

        var parts = db.CollectionGroup("parts").OrderBy(FieldPath.DocumentId).Limit(16);
        if (partCursor != null) parts = parts.StartAfter(partCursor);
        var sample = await parts.Select(FieldPath.DocumentId).GetSnapshotAsync(ct);
        foreach (var parent in sample.Documents.Select(p => p.Reference.Parent.Parent).Distinct())
        {
            if (parent?.Parent.Id == "portfolioBackups" && !(await parent.GetSnapshotAsync(ct)).Exists)
                report("orphan");
        }
        partCursor = sample.Count == 16 ? sample.Documents.Last() : null;
    }

    private Task<string> PurgeBatch(DocumentReference manifest, DocumentReference user, CancellationToken ct) =>
        user.Database.RunTransactionAsync(async tx =>
        {
            var doc = await tx.GetSnapshotAsync(manifest, ct);
            if (!doc.Exists) return "already removed";
            var saved = ParseStatus(doc, user.Id, maintenance: true);
            Check(saved.ExpiresAt <= Now() && saved.Status is "preparing" or "cleared" or "restored" or "purging");
            var revision = await tx.GetSnapshotAsync(user.Collection("consolidated").Document("revision"), ct);
            Check(!revision.Exists || (!revision.ContainsField("transfer") &&
                revision.GetValue<string>("ownerId") == user.Id));
            if (saved.Status is "cleared" or "restored")
                await Verify(tx, doc, saved, user.Id, ct);

            var batch = await tx.GetSnapshotAsync(manifest.Collection("parts").OrderBy(FieldPath.DocumentId).Limit(8), ct);
            foreach (var part in batch.Documents)
            {
                Check(part.GetValue<string>("ownerId") == user.Id &&
                    Digest(part.GetValue<List<Dictionary<string, object>>>("items")) == part.GetValue<string>("checksum"));
                tx.Delete(part.Reference);
            }
            if (batch.Count > 0)
            {
                tx.Update(manifest, "status", "purging");
                return $"purging parts={batch.Count}";
            }
            if (revision.Exists && revision.TryGetValue<string>("restoreId", out var id) && id == manifest.Id)
                tx.Update(revision.Reference, "restoreId", FieldValue.Delete);
            tx.Delete(manifest);
            return "purged";
        }, cancellationToken: ct);
}
