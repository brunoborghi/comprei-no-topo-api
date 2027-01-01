using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    internal Action<string, TimeSpan>? MeasureTransfer { get; init; }
    internal Action<string, int>? AfterTransferPart { get; init; }

    private static void StartTransfer(Transaction tx, Book book, DocumentSnapshot manifest, string phase)
    {
        tx.Update(book.State.Reference, new Dictionary<string, object>
        {
            ["transfer"] = manifest.Id,
            ["phase"] = phase,
            ["cursor"] = 0,
            ["transferSeal"] = manifest.GetValue<string>("checksum")
        });
        tx.Update(manifest.Reference, "status", phase);
    }

    public async Task<ResetStatus?> ResumeResetAsync(string uid, string id, long revision, CancellationToken ct)
    {
        var db = database();
        var user = UserDoc(db, uid);
        var doc = await Manifest(user, id).GetSnapshotAsync(ct);
        if (!doc.Exists) return null;
        var saved = ParseStatus(doc, uid);
        Check(saved.Revision == revision);
        if (saved.Status == "preparing") return null;
        if (saved.Status == "cleared")
        {
            var state = await user.Collection("consolidated").Document("revision").GetSnapshotAsync(ct);
            Check(state.Exists && state.GetValue<long>("revision") == checked(revision + 1) &&
                state.TryGetValue<string>("restoreId", out var restoreId) && restoreId == id &&
                !state.ContainsField("transfer"));
            return saved;
        }
        Check(saved.Status == "clearing");
        var rows = await db.RunContendedAsync(async tx =>
        {
            var latest = await tx.GetSnapshotAsync(doc.Reference, ct);
            var active = ParseStatus(latest, uid);
            Check(active.Status == "clearing" && active.Revision == revision);
            return await Verify(tx, latest, active, uid, ct);
        }, cancellationToken: ct);
        return await FinishTransfer(user, saved, rows, false, ct);
    }

    public async Task<ResetStatus> RestoreAsync(string uid, string id, CancellationToken ct)
    {
        var db = database();
        var user = UserDoc(db, uid);
        var (saved, rows) = await db.RunContendedAsync(async tx =>
        {
            var doc = await tx.GetSnapshotAsync(Manifest(user, id), ct);
            var state = ParseStatus(doc, uid);
            if (state.Status == "restored") return (state, new VerifiedCopy([], string.Empty, default));
            if (state.Status == "cleared")
            {
                var book = await ReadBookAsync(tx, user, ct, copies: true);
                Check(book.Revision == checked(state.Revision + 1) && book.State.GetValue<bool>("reset") &&
                    book.State.TryGetValue<string>("restoreId", out var restoreId) && restoreId == id && !Source(book).Any());
                Check((Layout(book.State) != null) == (doc.GetValue<int>("version") == 2));
                var verified = await Verify(tx, doc, state, uid, ct);
                Check(state.ExpiresAt > Now());
                StartTransfer(tx, book, doc, "restoring");
                return (state, verified);
            }
            Check(state.Status == "restoring");
            return (state, await Verify(tx, doc, state, uid, ct));
        }, cancellationToken: ct);
        if (saved.Status == "restored") return saved;
        return await FinishTransfer(user, saved, rows, true, ct);
    }

    // Keep the old revision fenced until all regular documents match the verified backup.
    // Projections must share the final revision's commit timestamp.
    private async Task<ResetStatus> FinishTransfer(DocumentReference user, ResetStatus saved,
        VerifiedCopy copy, bool restore, CancellationToken ct, int budget = int.MaxValue, JobLease? lease = null)
    {
        var phase = restore ? "restoring" : "clearing";
        var done = restore ? "restored" : "cleared";
        var revision = checked(saved.Revision + (restore ? 1 : 0));
        var manifest = Manifest(user, saved.Id);
        var revisionRef = user.Collection("consolidated").Document("revision");
        var normal = copy.Rows.Where(r => r.Group != "consolidated").ToList();
        var projection = copy.Rows.Where(r => r.Group == "consolidated").ToList();
        var chunks = Split(normal).Select(p => p.Count).ToArray();
        var offsets = new int[chunks.Length + 1];
        for (var i = 0; i < chunks.Length; i++) offsets[i + 1] = offsets[i] + chunks[i];
        // Verify already hashed every stored part in a single consistent snapshot.
        var seal = copy.Seal;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var advanced = await user.Database.RunContendedAsync(async tx =>
            {
                var doc = await tx.GetSnapshotAsync(manifest, ct);
                var status = ParseStatus(doc, user.Id);
                if (status.Status == done) return -1;
                Check(saved.Counts.All(pair => status.Counts[pair.Key] == pair.Value) &&
                    saved.ExpiresAt == status.ExpiresAt);
                Check(OriginalDeadline(doc, status).ExpiresAt == copy.AdmissionDeadline);
                var state = await tx.GetSnapshotAsync(revisionRef, ct);
                Check(status.Status == phase && status.Revision == saved.Revision &&
                    doc.GetValue<string>("checksum") == seal &&
                    state.GetValue<string>("ownerId") == user.Id && state.GetValue<long>("revision") == revision &&
                    state.TryGetValue<string>("transfer", out var active) && active == saved.Id &&
                    state.GetValue<string>("phase") == phase && state.GetValue<string>("transferSeal") == seal);
                Check((Layout(state) != null) == (doc.GetValue<int>("version") == 2));
                var cursor = state.GetValue<int>("cursor");
                Check(cursor >= 0 && cursor <= chunks.Length);
                if (cursor < chunks.Length)
                {
                    var batch = normal.GetRange(offsets[cursor], chunks[cursor]);
                    var refs = batch.Select(r => user.Collection(r.Group).Document(r.Id)).ToList();
                    var docs = await tx.GetAllSnapshotsAsync(refs, ct);
                    if (lease != null) await JobReservations.CheckAsync(tx, user.Database, lease, ct);
                    for (int i = 0; i < batch.Count; i++)
                    {
                        Check(docs[i].Reference.Equals(refs[i]));
                        if (restore)
                        {
                            Check(!docs[i].Exists);
                            tx.Create(refs[i], batch[i].Data);
                        }
                        else
                        {
                            Check(docs[i].Exists && Digest(docs[i].ToDictionary()) == Digest(batch[i].Data));
                            tx.Delete(refs[i]);
                        }
                    }
                    tx.Update(revisionRef, "cursor", cursor + 1);
                    return cursor + 1;
                }

                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var book = await ReadBookAsync(tx, user, ct, saved.Id,
                    restore ? normal.Count(r => r.Group == "transactions") : 0, copies: true);
                Check(book.TransactionCount == (restore ? saved.Counts["transactions"] : 0));
                MeasureTransfer?.Invoke("book", System.Diagnostics.Stopwatch.GetElapsedTime(started));
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                var observed = Source(book).ToList();
                var expected = restore ? normal : projection;
                Check(observed.Count == expected.Count && observed.Zip(expected).All(pair =>
                    Digest(EncodeRow(pair.First)) == Digest(EncodeRow(pair.Second))));
                MeasureTransfer?.Invoke("compare", System.Diagnostics.Stopwatch.GetElapsedTime(started));
                var texts = new List<DocumentReference>();
                if (!restore)
                    foreach (var name in PrivateTexts)
                        texts.AddRange((await tx.GetSnapshotAsync(user.Collection(name).Select(FieldPath.DocumentId).Limit(PrivateTextLimit), ct))
                            .Documents.Select(d => d.Reference));
                var next = checked(revision + 1);
                if (lease != null) await JobReservations.CheckAsync(tx, user.Database, lease, ct);
                foreach (var row in projection)
                {
                    var target = user.Collection(row.Group).Document(row.Id);
                    if (restore)
                    {
                        var data = new Dictionary<string, object>(row.Data) { ["projectionRevision"] = next };
                        tx.Create(target, data);
                    }
                    else tx.Delete(target);
                }
                // Derived data: not in the copy, and written again by the next reconciliation.
                if (!restore) tx.Delete(WealthDaily(user));
                foreach (var text in texts) tx.Delete(text);
                SetRevision(tx, book, next, restore ? saved.Counts["transactions"] : 0,
                    restore ? saved.Counts["assets"] : 0, !restore, restore ? null : saved.Id, restoring: restore,
                    planQuotes: restore && normal.Any(r => r.Group == "planQuotes"));
                if (!restore)
                {
                    // Legacy in-flight copies lack a policy snapshot. Fail closed without an approved window.
                    var days = doc.TryGetValue<int>("retentionDays", out var admitted) ? admitted : resetDays();
                    Check(days is > 0 and <= 365);
                    tx.Update(manifest, new Dictionary<string, object>
                    {
                        ["retentionDays"] = days,
                        ["retentionSeal"] = PolicySeal(doc, days),
                        ["clearedAt"] = FieldValue.ServerTimestamp
                    });
                }
                tx.Update(manifest, "status", done);
                return -1;
            }, cancellationToken: ct);
            if (advanced < 0) return ParseStatus(await manifest.GetSnapshotAsync(ct), user.Id, maintenance: true);
            AfterTransferPart?.Invoke(phase, advanced);
            if (--budget == 0) return saved;
        }
    }
}
