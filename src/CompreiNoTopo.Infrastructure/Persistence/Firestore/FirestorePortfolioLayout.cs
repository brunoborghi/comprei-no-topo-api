using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompreiNoTopo.LedgerLayout")]

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed record LedgerConversion(long Revision, int Rows, int DocumentsBefore, int DocumentsAfter,
    int Batches, int Writes, bool Resuming, bool Applied);

public sealed partial class FirestorePortfolioRepository
{
    private const string LayoutFence = "ledger-layout-v1";
    internal Action<int>? AfterLayoutBatch { get; init; }

    private sealed record Move(DocumentSnapshot[] From, DailyLedger.Item[] To, int Weight)
    {
        public int Writes => From.Select(x => x.Id).Union(To.Select(x => x.Id)).Count();
    }

    private static void RequireLayout(bool valid)
    {
        if (!valid) throw new PortfolioConflictException("Formato, titular, revisão ou conteúdo incompatível. Conversão suspensa.");
    }

    // The same digest applies to the two physical representations. Include
    // unrecognised typed fields, not just the values projected by the domain.
    private static (string Seal, int Rows, Move[][] Batches) Inspect(Book book, bool packed, bool mixed)
    {
        var uid = book.Profile.Id;
        var docs = book.Groups["transactions"];
        var singles = docs.Where(d => !d.ContainsField("rows")).ToDictionary(d => d.Id);
        var blocks = docs.Where(d => d.ContainsField("rows")).ToArray();
        if (!mixed) RequireLayout(book.Expanded == null ? blocks.Length == 0 : singles.Count == 0);
        DailyLedger.Current.Expand(blocks, uid);
        var raw = singles.Values.Select(d => new DailyLedger.Item(d.Id, d.ToDictionary())).ToArray();
        var rows = raw.Concat(blocks.SelectMany(DailyLedger.Unpack)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        RequireLayout(rows.Count == book.State.GetValue<int>("transactions") &&
            rows.DistinctBy(r => r.Id, StringComparer.Ordinal).Count() == rows.Count);
        foreach (var row in rows) DailyLedger.Day(row, uid);
        var hashes = rows.Select(r => Digest(new object[] { r.Id, r.Data })).ToList();
        foreach (var row in Source(book).Where(r => r.Group != "transactions"))
            hashes.Add(Digest(EncodeRow(row)));
        var seal = Digest(new object[] { uid, book.Revision, ImportEpoch(book), hashes.ToArray() });

        IEnumerable<Move> Moves()
        {
            if (packed)
            {
                foreach (var block in DailyLedger.Pack(uid, raw))
                {
                    var members = (Dictionary<string, object>)block.Data["rows"];
                    yield return new(members.Keys.Select(k => singles[k]).ToArray(),
                        [new(block.Id, block.Data)], block.Weight);
                }
            }
            else
            {
                foreach (var block in blocks)
                    yield return new([block], DailyLedger.Unpack(block).ToArray(), DailyLedger.Limit);
            }
        }

        var batches = new List<Move[]>();
        var batch = new List<Move>();
        int bytes = 0, writes = 0;
        foreach (var move in Moves())
        {
            if (bytes + move.Weight > 2_000_000 || writes + move.Writes > 240)
            {
                batches.Add(batch.ToArray());
                batch.Clear();
                bytes = writes = 0;
            }
            batch.Add(move);
            bytes += move.Weight;
            writes += move.Writes;
        }
        if (batch.Count > 0) batches.Add(batch.ToArray());
        return (seal, rows.Count, batches.ToArray());
    }

    // Administrative tool only. The HTTP host exposes neither the UID nor
    // the format switch. Each batch replaces complete, disjoint intervals.
    internal async Task<LedgerConversion> ConvertLedgerAsync(string uid, long revision, bool packed,
        bool apply, CancellationToken ct)
    {
        RequireLayout(!string.IsNullOrWhiteSpace(uid) && !uid.Contains('/') && revision > 0 && testLayout == null);
        var db = database();
        var user = UserDoc(db, uid);
        var state = user.Collection("consolidated").Document("revision");
        var ledger = user.Collection("transactions");
        var run = Guid.NewGuid().ToString("N");
        var (result, batches, fingerprint) = await db.RunTransactionAsync(async tx =>
        {
            var book = await ReadBookAsync(tx, user, ct, LayoutFence);
            var resuming = book.State.Exists && book.State.ContainsField("transfer");
            RequireLayout(book.State.Exists && book.Revision == revision &&
                book.State.GetValue<string>("ownerId") == uid && book.Summary.Exists &&
                book.Summary.GetValue<string>("ownerId") == uid &&
                book.Summary.GetValue<long>("projectionRevision") == revision &&
                book.State.GetValue<int>("assets") == book.Groups["assets"].Count &&
                !book.State.GetValue<bool>("reset") && (resuming || book.Current));
            ValidateHistory(book.Summary, book.History);
            var (seal, rows, steps) = Inspect(book, packed, resuming);
            if (resuming)
            {
                // An unfinished adoption can be rolled back immediately. Finish
                // an interrupted rollback before starting a new adoption.
                RequireLayout(book.State.GetValue<string>("transferSeal") == seal &&
                    (!packed || book.State.GetValue<bool>("layoutTarget")));
            }
            var change = resuming || (Layout(book.State) != null) != packed;
            var moves = steps.SelectMany(batch => batch).ToList();
            var report = new LedgerConversion(revision, rows, book.Groups["transactions"].Count,
                book.Groups["transactions"].Count + moves.Sum(m => m.To.Length - m.From.Length),
                steps.Length, moves.Sum(m => m.Writes), resuming, apply && change);
            if (report.Applied)
                tx.Update(state, new Dictionary<string, object>
                {
                    ["transfer"] = LayoutFence,
                    ["transferSeal"] = seal,
                    ["layoutRun"] = run,
                    ["layoutTarget"] = packed,
                    ["cursor"] = 0
                });
            return (report, steps, seal);
        }, cancellationToken: ct);
        if (!result.Applied) return result;

        void CheckFence(DocumentSnapshot doc, int cursor) => RequireLayout(
            doc.Exists && doc.GetValue<string>("ownerId") == uid && doc.GetValue<long>("revision") == revision &&
            doc.TryGetValue<string>("transfer", out var transfer) && transfer == LayoutFence &&
            doc.GetValue<string>("layoutRun") == run && doc.GetValue<string>("transferSeal") == fingerprint &&
            doc.GetValue<int>("cursor") == cursor && doc.GetValue<bool>("layoutTarget") == packed);

        for (var index = 0; index < batches.Length; index++)
        {
            var batch = batches[index];
            await db.RunTransactionAsync(async tx =>
            {
                CheckFence(await tx.GetSnapshotAsync(state, ct), index);
                var inputsToCheck = batch.SelectMany(m => m.From).ToArray();
                var actual = await tx.GetAllSnapshotsAsync(inputsToCheck.Select(d => d.Reference).ToArray(), ct);
                RequireLayout(actual.Count == inputsToCheck.Length && actual.Zip(inputsToCheck).All(p =>
                    p.First.Reference.Equals(p.Second.Reference) && p.First.UpdateTime == p.Second.UpdateTime));
                foreach (var move in batch)
                {
                    var inputs = move.From.ToDictionary(x => x.Id);
                    foreach (var old in move.From)
                        if (!move.To.Any(row => row.Id == old.Id))
                            tx.Delete(old.Reference, Precondition.LastUpdated(old.UpdateTime!.Value));
                    foreach (var row in move.To)
                    {
                        var reference = ledger.Document(row.Id);
                        if (inputs.ContainsKey(row.Id)) tx.Set(reference, row.Data);
                        else tx.Create(reference, row.Data);
                    }
                }
                tx.Update(state, "cursor", index + 1);
            }, cancellationToken: ct);
            AfterLayoutBatch?.Invoke(index + 1);
        }

        await db.RunTransactionAsync(async tx =>
        {
            var book = await ReadBookAsync(tx, user, ct, LayoutFence);
            CheckFence(book.State, batches.Length);
            var (seal, rows, pending) = Inspect(book, packed, true);
            RequireLayout(seal == fingerprint && rows == result.Rows && pending.Length == 0 &&
                book.Groups["transactions"].Count == result.DocumentsAfter);
            var fields = book.State.ToDictionary();
            foreach (var key in new[] { "transfer", "transferSeal", "layoutRun", "layoutTarget", "cursor", "ledgerLayout" })
                fields.Remove(key);
            if (packed) fields["ledgerLayout"] = 1;
            fields["updatedAt"] = FieldValue.ServerTimestamp;
            tx.Set(state, fields);
            // Keep financial revisions and import checkpoints. The new stamp
            // invalidates old cursors, write bases, previews and replica caches.
            tx.Update(book.Summary.Reference, "storagePublishedAt", FieldValue.ServerTimestamp);
            if (book.History != null) tx.Update(book.History.Reference, "storagePublishedAt", FieldValue.ServerTimestamp);
        }, cancellationToken: ct);
        return result;
    }
}
