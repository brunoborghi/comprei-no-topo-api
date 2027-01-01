using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Insights;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// In the database of the API, which no client reaches. No document has what was sent to the model.
public sealed class FirestoreInsightStore(FirestoreDbFactory factory) : IInsightStore
{
    internal const string Letters = "letters", Answers = "answers", Theses = "theses", Compass = "compass", Seen = "seen";
    // How many letters past the limit one write takes away. There is one a week, so this is only for a limit made smaller.
    private const int CutAtOnce = 10;

    private static DocumentReference User(FirestoreDb db, string uid) => db.Collection("users").Document(uid);

    public Task<IReadOnlyList<WeeklyLetter>> ReadLettersAsync(string uid, int limit, CancellationToken ct) => Guard<IReadOnlyList<WeeklyLetter>>(async db =>
        [.. (await User(db, uid).Collection(Letters).OrderByDescending("week").Limit(limit).GetSnapshotAsync(ct)).Documents.Select(Letter)]);

    public Task<WeeklyLetter?> ReadLetterAsync(string uid, string week, CancellationToken ct) => Guard(async db =>
        await User(db, uid).Collection(Letters).Document(week).GetSnapshotAsync(ct) is { Exists: true } found ? Letter(found) : null);

    public Task<WeeklyLetter> AddLetterAsync(string uid, WeeklyLetter letter, CancellationToken ct) => Guard(db => db.RunContendedAsync(async tx =>
    {
        var letters = User(db, uid).Collection(Letters);
        var target = letters.Document(letter.Week);
        if (await tx.GetSnapshotAsync(target, ct) is { Exists: true } stored) return Letter(stored);
        var kept = await tx.GetSnapshotAsync(letters.OrderByDescending("week").Limit(ReadLetters.Kept - 1 + CutAtOnce), ct);
        tx.Create(target, new Dictionary<string, object>
        {
            ["week"] = letter.Week,
            ["opening"] = letter.Opening,
            ["items"] = letter.Items.Select(i => new Dictionary<string, object> { ["findingId"] = i.FindingId, ["text"] = i.Text }).ToArray(),
            ["closing"] = letter.Closing,
            ["findingIds"] = letter.FindingIds.ToArray(),
            ["model"] = letter.Model,
            ["usedFallback"] = letter.UsedFallback,
            ["generatedAt"] = Timestamp.FromDateTimeOffset(letter.GeneratedAt)
        });
        foreach (var old in kept.Documents.Skip(ReadLetters.Kept - 1)) tx.Delete(old.Reference);
        return letter;
    }, ct));

    public Task<StoredAnswer?> ReadAnswerAsync(string uid, string question, CancellationToken ct) => Guard(async db =>
        await User(db, uid).Collection(Answers).Document(question).GetSnapshotAsync(ct) is { Exists: true } found
            ? new StoredAnswer(found.Id, Text(found, "revision") ?? "", Text(found, "text") ?? "", Text(found, "model") ?? "", Instant(found, "generatedAt") ?? default)
            : null);

    public Task SaveAnswerAsync(string uid, StoredAnswer answer, CancellationToken ct) => Guard(db =>
        User(db, uid).Collection(Answers).Document(answer.Question).SetAsync(new Dictionary<string, object>
        {
            ["question"] = answer.Question,
            ["revision"] = answer.Revision,
            ["text"] = answer.Text,
            ["model"] = answer.Model,
            ["generatedAt"] = Timestamp.FromDateTimeOffset(answer.GeneratedAt)
        }, cancellationToken: ct));

    public Task<IReadOnlyList<Thesis>> ReadThesesAsync(string uid, CancellationToken ct) => Guard<IReadOnlyList<Thesis>>(async db =>
        [.. (await User(db, uid).Collection(Theses).OrderBy("ticker").Limit(ManageTheses.Kept).GetSnapshotAsync(ct)).Documents.Select(ReadThesis)]);

    public Task<Thesis?> ReadThesisAsync(string uid, string ticker, CancellationToken ct) => Guard(async db =>
        await User(db, uid).Collection(Theses).Document(ticker).GetSnapshotAsync(ct) is { Exists: true } found ? ReadThesis(found) : null);

    public Task<ThesisSaved> SaveThesisAsync(string uid, string ticker, string text, int? baseVersion, DateTimeOffset now, CancellationToken ct) =>
        Guard(db => db.RunContendedAsync(async tx =>
        {
            var theses = User(db, uid).Collection(Theses);
            var target = theses.Document(ticker);
            var found = await tx.GetSnapshotAsync(target, ct);
            var stored = found.Exists ? ReadThesis(found) : null;
            if (stored?.Version != baseVersion) return new ThesisSaved(ThesisOutcome.Conflict);
            if (stored?.Text == text) return new(ThesisOutcome.Saved, stored);
            if (stored is null)
            {
                var all = await tx.GetSnapshotAsync(theses.Select(FieldPath.DocumentId).Limit(ManageTheses.Kept), ct);
                if (all.Count >= ManageTheses.Kept) return new(ThesisOutcome.TooMany);
            }
            var next = new Thesis(ticker, text, (stored?.Version ?? 0) + 1, now);
            // The whole document, so that the verdict about the other text goes away.
            tx.Set(target, new Dictionary<string, object>
            {
                ["ticker"] = ticker,
                ["text"] = text,
                ["version"] = next.Version,
                ["updatedAt"] = Timestamp.FromDateTimeOffset(now)
            });
            return new(ThesisOutcome.Saved, next);
        }, ct));

    public Task<Thesis?> SaveVerdictAsync(string uid, string ticker, int version, ThesisVerdict verdict, CancellationToken ct) =>
        Guard(db => db.RunContendedAsync(async tx =>
        {
            var target = User(db, uid).Collection(Theses).Document(ticker);
            var found = await tx.GetSnapshotAsync(target, ct);
            if (!found.Exists || ReadThesis(found) is not { } stored || stored.Version != version) return null;
            tx.Update(target, new Dictionary<string, object?>
            {
                ["verdict"] = verdict.Verdict,
                ["reason"] = verdict.Reason,
                ["reference"] = verdict.Reference,
                ["checkedAt"] = Timestamp.FromDateTimeOffset(verdict.CheckedAt),
                ["model"] = verdict.Model
            }!);
            return stored with { Verdict = verdict.Verdict, Reason = verdict.Reason, Reference = verdict.Reference, CheckedAt = verdict.CheckedAt, Model = verdict.Model };
        }, ct));

    public Task DeleteThesisAsync(string uid, string ticker, CancellationToken ct) => Guard(db =>
        User(db, uid).Collection(Theses).Document(ticker).DeleteAsync(cancellationToken: ct));

    public Task<IReadOnlyList<string>> ReadSeenAsync(string uid, CancellationToken ct) => Guard(async db =>
        Ids(await User(db, uid).Collection(Compass).Document(Seen).GetSnapshotAsync(ct)));

    public Task<IReadOnlyList<string>> MarkSeenAsync(string uid, IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken ct) =>
        Guard(db => db.RunContendedAsync(async tx =>
        {
            var target = User(db, uid).Collection(Compass).Document(Seen);
            var stored = Ids(await tx.GetSnapshotAsync(target, ct));
            var next = TrackSeenFindings.Join(stored, ids);
            if (!next.SequenceEqual(stored))
                tx.Set(target, new Dictionary<string, object> { ["ids"] = next.ToArray(), ["updatedAt"] = Timestamp.FromDateTimeOffset(now) });
            return next;
        }, ct));

    private static IReadOnlyList<string> Ids(DocumentSnapshot found) => Texts(found, "ids");

    private static WeeklyLetter Letter(DocumentSnapshot found) => new(found.Id, Text(found, "opening") ?? "",
        [.. List(found, "items").OfType<Dictionary<string, object>>().Select(i =>
            new LetterItem(i.GetValueOrDefault("findingId") as string ?? "", i.GetValueOrDefault("text") as string ?? ""))],
        Text(found, "closing") ?? "", Texts(found, "findingIds"), Text(found, "model") ?? "",
        Field(found, "usedFallback") is true, Instant(found, "generatedAt") ?? default);

    private static Thesis ReadThesis(DocumentSnapshot found) => new(found.Id, Text(found, "text") ?? "",
        Field(found, "version") is long version and > 0 and <= int.MaxValue ? (int)version : 0, Instant(found, "updatedAt") ?? default,
        Text(found, "verdict"), Text(found, "reason"), Text(found, "reference"), Instant(found, "checkedAt"), Text(found, "model"));

    private static object? Field(DocumentSnapshot found, string name) => found.Exists && found.TryGetValue<object>(name, out var value) ? value : null;
    private static string? Text(DocumentSnapshot found, string name) => Field(found, name) as string;
    private static DateTimeOffset? Instant(DocumentSnapshot found, string name) => Field(found, name) is Timestamp at ? at.ToDateTimeOffset() : null;
    private static List<object> List(DocumentSnapshot found, string name) => Field(found, name) as List<object> ?? [];
    private static string[] Texts(DocumentSnapshot found, string name) => [.. List(found, name).OfType<string>()];

    private Task Guard(Func<FirestoreDb, Task> action) => Guard(async db =>
    {
        await action(db);
        return true;
    });

    private async Task<T> Guard<T>(Func<FirestoreDb, Task<T>> action)
    {
        try { return await action(factory.GetRequiredDb()); }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("Os textos da Bússola não puderam ser lidos ou gravados. Tente novamente em instantes.");
        }
    }
}
