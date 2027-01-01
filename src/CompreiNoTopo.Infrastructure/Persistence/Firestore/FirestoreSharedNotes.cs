using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// One document for each ticker, with public data only.
public sealed class FirestoreSharedNotes(FirestoreDbFactory factory) : ISharedNotes
{
    private static DocumentReference Note(FirestoreDb db, string ticker) =>
        db.Collection("market").Document("shared").Collection("earningsNotes").Document(ticker);

    public Task<EarningsNote?> ReadAsync(string ticker, CancellationToken ct) => Guard(async db =>
    {
        var found = await Note(db, ticker).GetSnapshotAsync(ct);
        if (!found.Exists) return null;
        string Text(string name) => found.TryGetValue<object>(name, out var value) && value is string text ? text : "";
        return new EarningsNote(found.Id, Text("endDate"), Text("headline"),
            found.TryGetValue<object>("changes", out var changes) && changes is List<object> items ? [.. items.OfType<string>()] : [],
            Text("watch"), Text("model"), found.TryGetValue<object>("generatedAt", out var at) && at is Timestamp time ? time.ToDateTimeOffset() : default);
    });

    public Task SaveAsync(EarningsNote note, CancellationToken ct) => Guard(db => db.RunContendedAsync(async tx =>
    {
        var target = Note(db, note.Ticker);
        var found = await tx.GetSnapshotAsync(target, ct);
        if (found.Exists && found.TryGetValue<object>("endDate", out var end) && string.CompareOrdinal(end as string, note.EndDate) > 0) return false;
        tx.Set(target, new Dictionary<string, object>
        {
            ["ticker"] = note.Ticker,
            ["endDate"] = note.EndDate,
            ["headline"] = note.Headline,
            ["changes"] = note.Changes.ToArray(),
            ["watch"] = note.Watch,
            ["model"] = note.Model,
            ["generatedAt"] = Timestamp.FromDateTimeOffset(note.GeneratedAt)
        });
        return true;
    }, ct));

    private async Task<T> Guard<T>(Func<FirestoreDb, Task<T>> action)
    {
        try { return await action(factory.GetRequiredDb()); }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("O resumo do balanço não pôde ser lido ou gravado. Tente novamente em instantes.");
        }
    }
}
