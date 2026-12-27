using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    public Task PublishHistoryAsync(PortfolioSnapshot basis, IReadOnlyList<MonthlyWealthPoint> points,
        JobPublication publication, CancellationToken ct)
    {
        var db = database();
        var user = UserDoc(db, basis.OwnerId);
        basis.RequireComplete(user.Id).RequireCurrent(releases);
        var rows = points.Select(p => new Dictionary<string, object>
        {
            ["month"] = p.Month,
            ["label"] = p.Label,
            ["wealthBrl"] = p.WealthBrl,
            ["investedBrl"] = p.InvestedBrl
        }).ToList();
        return db.RunTransactionAsync(async tx =>
        {
            var book = await ReadBookAsync(tx, user, ct);
            if (!book.Current || basis.Coverage!.Revision != book.Revision || basis.Coverage.ReadToken != book.Token)
                throw new PortfolioConflictException("Carteira alterada durante a recuperação do histórico.");
            if (!await JobReservations.StageAsync(tx, db, publication, ct)) return;
            tx.Update(book.Summary.Reference, "monthlyHistory", rows);
            // The projection is current only when all three documents have the same commit time.
            tx.Update(book.State.Reference, "historyRebuiltAt", FieldValue.ServerTimestamp);
            if (book.History != null) tx.Update(book.History.Reference, "historyRebuiltAt", FieldValue.ServerTimestamp);
        }, cancellationToken: ct);
    }

    internal Task RunMaintenanceAsync(bool recover, bool purge, Action<string> report, CancellationToken ct) =>
        ScanAsync(null, recover, purge, report, ct);

    public Task RunReservedMaintenanceAsync(JobLease lease, bool recover, bool purge, Action<string> report, CancellationToken ct) =>
        ScanAsync(lease, recover && !lease.Rehearsal, purge && !lease.Rehearsal, report, ct);

    private async Task ScanAsync(JobLease? lease, bool recover, bool purge, Action<string> report, CancellationToken ct)
    {
        var db = database();
        if (lease?.Step("page").Completed == true) return;
        var slot = lease == null ? null : await db.Collection("jobSlots").Document(lease.Slot).GetSnapshotAsync(ct);
        var query = db.CollectionGroup("portfolioBackups").OrderBy(FieldPath.DocumentId).Limit(4);
        if (slot != null && slot.TryGetValue<DocumentReference>("manifestCursor", out var scanCursor))
            query = query.StartAfter(scanCursor);
        var page = await query.GetSnapshotAsync(ct);
        foreach (var doc in page.Documents)
        {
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
                    var result = await FinishTransfer(user, saved, rows, saved.Status == "restoring", ct, budget: 27, lease: lease);
                    report($"{result.Status} elapsedMs={started.ElapsedMilliseconds}");
                }
                else if (saved.ExpiresAt <= Now())
                {
                    report("expired");
                    if (purge) report(await PurgeBatch(doc.Reference, user, lease, ct));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not JobUnavailableException)
            {
                report($"isolated {ex.GetType().Name}");
            }
        }
        var parts = db.CollectionGroup("parts").OrderBy(FieldPath.DocumentId).Limit(16);
        if (slot != null && slot.TryGetValue<DocumentReference>("partCursor", out var partCursor))
            parts = parts.StartAfter(partCursor);
        var sample = await parts.Select(FieldPath.DocumentId).GetSnapshotAsync(ct);
        foreach (var parent in sample.Documents.Select(p => p.Reference.Parent.Parent).Distinct())
        {
            if (parent?.Parent.Id == "portfolioBackups" && !(await parent.GetSnapshotAsync(ct)).Exists)
                report("orphan");
        }
        if (slot != null)
            await db.RunTransactionAsync(async tx =>
            {
                if (!await JobReservations.StageAsync(tx, db, lease!.Step("page"), ct)) return;
                tx.Update(slot.Reference, new Dictionary<string, object>
                {
                    ["manifestCursor"] = page.Count == 4 ? page.Documents[^1].Reference : FieldValue.Delete,
                    ["partCursor"] = sample.Count == 16 ? sample.Documents[^1].Reference : FieldValue.Delete
                });
            }, cancellationToken: ct);
    }

    private Task<string> PurgeBatch(DocumentReference manifest, DocumentReference user, JobLease? lease, CancellationToken ct) =>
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
            if (lease != null && !await JobReservations.StageAsync(tx, user.Database, lease.Step(manifest.Path), ct))
                return "replayed";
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
