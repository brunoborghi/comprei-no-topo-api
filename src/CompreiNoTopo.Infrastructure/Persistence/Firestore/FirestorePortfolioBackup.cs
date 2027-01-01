using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    private readonly Func<int> resetDays;
    internal Action<int, long>? BackupMeasured { get; init; }
    internal Action<int>? AfterBackupPart { get; init; }
    private static readonly string[] ResetGroups = ["transactions", "assets", "customProducts", "corporateEventOverrides", "planQuotes", PlanArchives, "consolidated"];
    // Texts about the book that is gone. The reset deletes them and no copy has them: a restore does not bring them back.
    // The theses are words of the investor and stay, as the count of the day does.
    private static readonly string[] PrivateTexts = [FirestoreInsightStore.Letters, FirestoreInsightStore.Answers, FirestoreInsightStore.Compass];
    // Well above what each one keeps.
    private const int PrivateTextLimit = 100;
    // A copy without a plan is stored exactly as before these groups existed.
    private static readonly string[] PlanGroups = ["planQuotes", PlanArchives];
    private static Dictionary<string, int> Stored(Dictionary<string, int> counts) =>
        counts.Where(pair => pair.Value != 0 || !PlanGroups.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
    private static DocumentReference Manifest(DocumentReference user, string id) => user.Collection("portfolioBackups").Document(id);

    private static PortfolioConflictException InvalidCopy() =>
        new("Cópia incompleta, inválida ou de outra revisão. Nenhum dado foi substituído. Atualize a carteira.");

    private static void Check(bool valid)
    {
        if (!valid) throw InvalidCopy();
    }

    // Canonical typed representation for hashing only. Firestore retains the original field types.
    private static object Canonical(object? value) => value switch
    {
        null => new object[] { "null" },
        IDictionary<string, object> map => new object[] { "map", map.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new object[] { x.Key, Canonical(x.Value) }).ToArray() },
        Blob blob => new object[] { "bytes", blob.ByteString.ToBase64() },
        byte[] bytes => new object[] { "bytes", Convert.ToBase64String(bytes) },
        System.Collections.IEnumerable list when value is not string =>
            new object[] { "list", list.Cast<object?>().Select(Canonical).ToArray() },
        Timestamp time => new object[] { "timestamp", time.ToString() },
        double number when double.IsFinite(number) => new object[] { "double", number },
        string or long or bool => new object[] { value.GetType().Name, value },
        _ => throw InvalidCopy()
    };

    private static byte[] Bytes(object value) => JsonSerializer.SerializeToUtf8Bytes(Canonical(value));
    internal static int RowWeight(Dictionary<string, object> row)
    {
        // Timestamps are transforms until commit. Reserve more than their
        // canonical size instead of persisting a client-side approximation.
        var fields = row.ToDictionary(p => p.Key, p => ReferenceEquals(p.Value, FieldValue.ServerTimestamp)
            ? new string('0', 64) : p.Value);
        return Bytes(fields).Length;
    }

    private static string Digest(object value) => Convert.ToHexString(SHA256.HashData(Bytes(value)));

    private sealed record Row(string Group, string Id, Dictionary<string, object> Data);
    private static Dictionary<string, object> EncodeRow(Row row) =>
        new() { ["group"] = row.Group, ["id"] = row.Id, ["data"] = row.Data };

    private static IEnumerable<Row> Source(Book book)
    {
        foreach (var name in ResetGroups)
        {
            if (name == "consolidated") continue;
            foreach (var doc in name == PlanArchives ? book.Archives : book.Groups[name])
                yield return new(name, doc.Id, doc.ToDictionary());
        }
        if (book.History != null) yield return new("consolidated", "returns", book.History.ToDictionary());
        if (book.Summary.Exists) yield return new("consolidated", "summary", book.Summary.ToDictionary());
    }

    // v2 retains the physical block and its upper boundary exactly, while
    // the public status and the revision count logical movements.
    private static Dictionary<string, int> Counts(IEnumerable<Row> rows, bool packed = false)
    {
        var result = ResetGroups.ToDictionary(name => name, _ => 0);
        foreach (var row in rows)
        {
            if (packed && row.Group == "transactions")
            {
                if (row.Data.GetValueOrDefault("rows") is not Dictionary<string, object> members ||
                    members.Count is < 1 or > DailyLedger.Capacity) throw InvalidCopy();
                result[row.Group] += members.Count;
            }
            else result[row.Group]++;
        }
        return result;
    }

    private const int MaxParts = 128;

    private static bool CanBackUp(Book book)
    {
        try { return Split(Source(book)).Take(MaxParts + 1).Count() is > 0 and <= MaxParts; }
        catch (PortfolioConflictException) { return false; }
    }

    private static IEnumerable<List<Dictionary<string, object>>> Split(IEnumerable<Row> rows)
    {
        var part = new List<Dictionary<string, object>>();
        var size = 0;
        foreach (var row in rows)
        {
            var item = EncodeRow(row);
            var length = Bytes(item).Length;
            Check(length <= 600_000);
            if (part.Count == 400 || size + length > 600_000)
            {
                yield return part;
                part = [];
                size = 0;
            }
            part.Add(item);
            size += length;
        }
        if (part.Count > 0) yield return part;
    }

    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    private ResetStatus ParseStatus(DocumentSnapshot doc, string uid, bool maintenance = false)
    {
        Check(doc.Exists && doc.TryGetValue<string>("ownerId", out var owner) && owner == uid &&
            doc.TryGetValue<long>("version", out var version) && version is 1 or 2 &&
            doc.TryGetValue<string>("id", out var id) && id == doc.Id);
        Dictionary<string, int> ReadCounts(string field)
        {
            Check(doc.TryGetValue<Dictionary<string, int>>(field, out var counts) &&
                counts.All(pair => ResetGroups.Contains(pair.Key) && pair.Value >= 0) &&
                ResetGroups.All(k => counts.ContainsKey(k) || PlanGroups.Contains(k)));
            foreach (var name in PlanGroups) counts!.TryAdd(name, 0);
            return counts!;
        }
        Check(doc.TryGetValue<Timestamp>("expiresAt", out var expiry));
        // A transfer admitted within retention must finish even after a process restart.
        var deadline = expiry.ToDateTimeOffset();
        if (doc.ContainsField("retentionDays") || doc.ContainsField("retentionSeal"))
        {
            var days = doc.GetValue<int>("retentionDays");
            Check(days is > 0 and <= 365 && doc.GetValue<string>("retentionSeal") == PolicySeal(doc, days));
            if (doc.GetValue<string>("status") != "clearing") Check(doc.ContainsField("clearedAt"));
        }
        if (doc.TryGetValue<Timestamp>("clearedAt", out var cleared))
        {
            var days = doc.GetValue<int>("retentionDays");
            Check(days is > 0 and <= 365);
            var until = cleared.ToDateTimeOffset().AddDays(days);
            if (until > deadline) deadline = until;
        }
        if (!maintenance && deadline <= Now() &&
            !(doc.TryGetValue<string>("status", out var phase) && phase is "clearing" or "restoring"))
            throw new PortfolioConflictException("Prazo da cópia expirado. Nenhuma alteração foi aplicada.");
        Check(doc.TryGetValue<long>("revision", out var revision));
        Check(doc.TryGetValue<string>("status", out var status) &&
            (status is "preparing" or "clearing" or "cleared" or "restoring" or "restored" ||
             maintenance && status == "purging"));
        return new(doc.Id, revision, status!, deadline, ReadCounts("counts"), ReadCounts("progress"));
    }

    public async Task<ResetStatus?> ResetStatusAsync(string uid, string id, CancellationToken ct)
    {
        var doc = await Manifest(UserDoc(database(), uid), id).GetSnapshotAsync(ct);
        return doc.Exists ? ParseStatus(doc, uid) : null;
    }

    private static string PolicySeal(DocumentSnapshot doc, int days) =>
        Digest(new object[] { doc.Reference.Path, doc.GetValue<string>("checksum"), (long)days });

    private static ResetStatus OriginalDeadline(DocumentSnapshot doc, ResetStatus state) =>
        state with { ExpiresAt = doc.GetValue<Timestamp>("expiresAt").ToDateTimeOffset() };

    private static string Seal(ResetStatus state, IEnumerable<string> hashes) =>
        Digest(new object[] { state.Id, state.Revision, state.ExpiresAt.ToUnixTimeMilliseconds(), hashes.ToArray() });

    // Rehydrate into an isolated in-memory collection. No user paths are taken from the backup.
    private sealed record VerifiedCopy(List<Row> Rows, string Seal, DateTimeOffset AdmissionDeadline);

    private static async Task<VerifiedCopy> Verify(Transaction tx, DocumentSnapshot doc, ResetStatus state, string uid, CancellationToken ct)
    {
        var parts = await tx.GetSnapshotAsync(doc.Reference.Collection("parts").OrderBy(FieldPath.DocumentId).Limit(MaxParts + 1), ct);
        Check(doc.TryGetValue<long>("parts", out var count) && count is > 0 and <= MaxParts && count == parts.Count);
        var rows = new List<Row>();
        var hashes = new List<string>();
        var keys = new HashSet<(string, string)>();
        foreach (var part in parts.Documents)
        {
            Check(part.Id == $"{hashes.Count:D6}" && part.TryGetValue<string>("ownerId", out var owner) && owner == uid);
            Check(part.TryGetValue<List<Dictionary<string, object>>>("items", out var items) && items.Count is > 0 and <= 400);
            var hash = Digest(items!);
            Check(part.TryGetValue<string>("checksum", out var expected) && hash == expected);
            hashes.Add(hash);
            foreach (var item in items!)
            {
                if (item.GetValueOrDefault("group") is not string group || !ResetGroups.Contains(group) ||
                    item.GetValueOrDefault("id") is not string id || id.Length == 0 || id.Contains('/') ||
                    group == "consolidated" && id is not ("summary" or "returns") || !keys.Add((group, id)) ||
                    item.GetValueOrDefault("data") is not Dictionary<string, object> data ||
                    data.TryGetValue("ownerId", out var ownerId) && !Equals(ownerId, uid)) throw InvalidCopy();
                rows.Add(new(group, id, data));
            }
        }
        Check(doc.TryGetValue<string>("checksum", out var seal) && seal == Seal(OriginalDeadline(doc, state), hashes));
        var packed = doc.GetValue<int>("version") == 2;
        if (packed) Check(doc.GetValue<int>("physicalProgress") == rows.Count);
        foreach (var (name, n) in Counts(rows, packed)) Check(state.Counts[name] == n && state.Progress[name] == n);
        return new(rows, seal!, OriginalDeadline(doc, state).ExpiresAt);
    }

    public async Task<Dictionary<string, int>> ResetPortfolioCollectionsAsync(PortfolioSnapshot basis, CancellationToken ct)
    {
        basis.RequireComplete(basis.OwnerId).RequireCurrent(releases);
        var days = resetDays();
        if (days <= 0 || days > 365)
            throw new FirestoreUnavailableException("Reset pausado até a aprovação da retenção e da recuperação da cópia.");
        var db = database();
        var uid = basis.OwnerId;
        var user = UserDoc(db, uid);
        var id = basis.Coverage!.ResetPreview ?? throw InvalidCopy();
        var manifest = Manifest(user, id);
        var book = await db.RunContendedAsync(tx => ReadBookAsync(tx, user, ct, copies: true), cancellationToken: ct);
        Check(book.Token == basis.Coverage.ReadToken && book.Revision == basis.Coverage.Revision);
        var rows = Source(book).ToList();
        if (!book.Current || rows.Count == 0)
            throw new PortfolioConflictException("Reconcilie a carteira antes de zerar.");
        var parts = Split(rows).ToList();
        if (parts.Count > MaxParts)
            throw new PortfolioConflictException("Cópia acima do limite segmentado. Carteira preservada.");
        long serialized = 0;
        var hashes = parts.Select(p =>
        {
            var bytes = Bytes(p);
            serialized += bytes.Length;
            return Convert.ToHexString(SHA256.HashData(bytes));
        }).ToArray();
        BackupMeasured?.Invoke(parts.Count, serialized);
        var packed = Layout(book.State) != null;
        var counts = Counts(rows, packed);
        Check(counts["transactions"] == book.TransactionCount);
        var state = new ResetStatus(id, book.Revision, "preparing",
            DateTimeOffset.FromUnixTimeMilliseconds(Now().AddDays(days).ToUnixTimeMilliseconds()), counts, Counts([]));
        await db.RunContendedAsync(async tx =>
        {
            var existing = await tx.GetSnapshotAsync(manifest, ct);
            if (!existing.Exists)
                tx.Create(manifest, new
                {
                    ownerId = uid,
                    version = packed ? 2 : 1,
                    physicalProgress = 0,
                    id,
                    revision = book.Revision,
                    status = state.Status,
                    counts = Stored(counts),
                    progress = Stored(state.Progress),
                    parts = parts.Count,
                    expiresAt = state.ExpiresAt,
                    checksum = Seal(state, hashes)
                });
        }, cancellationToken: ct);

        int offset = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var index = i;
            var next = offset + parts[i].Count;
            await db.RunContendedAsync(async tx =>
            {
                var doc = await tx.GetSnapshotAsync(manifest, ct);
                var saved = ParseStatus(doc, uid);
                Check(saved.Status == "preparing" && saved.Revision == book.Revision &&
                    doc.TryGetValue<long>("parts", out var partCount) && partCount == parts.Count &&
                    counts.All(pair => saved.Counts[pair.Key] == pair.Value) &&
                    doc.TryGetValue<string>("checksum", out var seal) && seal == Seal(saved, hashes));
                Check(doc.GetValue<int>("version") == (packed ? 2 : 1));
                var completed = packed ? doc.GetValue<long>("physicalProgress") : saved.Progress.Values.Sum(n => (long)n);
                Check(completed >= 0 && completed <= rows.Count && Counts(rows.Take((int)completed), packed)
                    .All(pair => saved.Progress[pair.Key] == pair.Value));
                var target = manifest.Collection("parts").Document($"{index:D6}");
                var existing = await tx.GetSnapshotAsync(target, ct);
                if (completed >= next)
                {
                    Check(existing.Exists && existing.TryGetValue<string>("ownerId", out var owner) && owner == uid &&
                        existing.TryGetValue<string>("checksum", out var hash) && hash == hashes[index] &&
                        existing.TryGetValue<List<Dictionary<string, object>>>("items", out var items) && Digest(items) == hash);
                    return;
                }
                Check(completed == offset && !existing.Exists);
                tx.Create(target,
                    new { ownerId = uid, checksum = hashes[index], items = parts[index] });
                var progress = new Dictionary<string, object> { ["progress"] = Stored(Counts(rows.Take(next), packed)) };
                if (packed) progress["physicalProgress"] = next;
                tx.Update(manifest, progress);
            }, cancellationToken: ct);
            offset = next;
            AfterBackupPart?.Invoke(offset);
        }

        var ready = await db.RunContendedAsync(async tx =>
        {
            var current = await ReadBookAsync(tx, user, ct, copies: true);
            Check(current.Token == book.Token && current.Revision == book.Revision);
            Check(current.Archives.Select(d => (d.Id, d.UpdateTime)).SequenceEqual(book.Archives.Select(d => (d.Id, d.UpdateTime))));
            var doc = await tx.GetSnapshotAsync(manifest, ct);
            var saved = ParseStatus(doc, uid);
            Check(saved.Status == "preparing" && saved.Revision == book.Revision);
            var restored = await Verify(tx, doc, saved, uid, ct);
            Check(rows.Count == restored.Rows.Count && rows.Zip(restored.Rows).All(pair =>
                Digest(EncodeRow(pair.First)) == Digest(EncodeRow(pair.Second))));
            Check(resetDays() == days && saved.ExpiresAt > Now());
            tx.Update(manifest, new Dictionary<string, object>
            {
                ["retentionDays"] = days,
                ["retentionSeal"] = PolicySeal(doc, days)
            });
            StartTransfer(tx, current, doc, "clearing");
            return (saved, restored);
        }, cancellationToken: ct);
        await FinishTransfer(user, ready.saved, ready.restored, false, ct);
        return counts;
    }
}
