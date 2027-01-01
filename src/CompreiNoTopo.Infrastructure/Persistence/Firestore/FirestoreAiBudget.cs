using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// The count of the investor is one document for each UTC day. The one of everybody is what FirestoreAiUsage already stores.
public sealed class FirestoreAiBudget(FirestoreDbFactory factory, ISettings settings, TimeProvider clock) : IAiBudget
{
    internal const int DaysKept = 35, CutAtOnce = 10;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private static CollectionReference Days(FirestoreDb db, string uid) => db.Collection("users").Document(uid).Collection("aiDays");

    public async Task TakeAsync(string uid, CancellationToken ct)
    {
        // Without a database there is no count, as in the record of use. One that is there and does not answer refuses.
        if (!factory.IsConfigured) return;
        var (db, today) = (factory.GetRequiredDb(), Today);
        var first = await Guard(async () =>
        {
            // Outside the transaction, which would dispute the document with the record of each call. The total is a soft limit.
            if (await TotalAsync(db, today, ct) >= settings.Int("ai.dailyTotal")) throw new DailyLimitException(DailyLimitException.Total);
            return await db.RunContendedAsync(async tx =>
            {
                var day = Days(db, uid).Document(FirestoreAiUsage.Text(today));
                var found = await tx.GetSnapshotAsync(day, ct);
                if (Calls(found) >= settings.Int("ai.dailyPerOwner")) throw new DailyLimitException(DailyLimitException.Owner);
                tx.Set(day, new Dictionary<string, object> { ["day"] = day.Id, ["calls"] = FieldValue.Increment(1) }, SetOptions.MergeAll);
                return !found.Exists;
            }, ct);
        });
        if (first) await CutAsync(db, uid, today, ct);
    }

    public Task<AiBudgetResponse> ReadAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        var (db, today) = (factory.GetRequiredDb(), Today);
        var own = Days(db, uid).Document(FirestoreAiUsage.Text(today)).GetSnapshotAsync(ct);
        var total = TotalAsync(db, today, ct);
        await Task.WhenAll(own, total);
        var (used, limit) = (Calls(await own), settings.Int("ai.dailyPerOwner"));
        return new AiBudgetResponse(FirestoreAiUsage.Text(today), used, limit, Math.Max(0, limit - used), await total >= settings.Int("ai.dailyTotal"));
    });

    private static int Calls(DocumentSnapshot day) =>
        day.Exists && day.TryGetValue<long>("calls", out var calls) ? (int)Math.Clamp(calls, 0, int.MaxValue) : 0;

    private static async Task<long> TotalAsync(FirestoreDb db, DateOnly today, CancellationToken ct)
    {
        var found = await FirestoreAiUsage.Days(db).Document(FirestoreAiUsage.Text(today)).GetSnapshotAsync(ct);
        return found.Exists ? FirestoreAiUsage.Parse(found.Id, found.ToDictionary()).Entries.Sum(e => (long)e.Calls) : 0;
    }

    /// Once a day for each investor. The call already counted does not fail because of it.
    private static async Task CutAsync(FirestoreDb db, string uid, DateOnly today, CancellationToken ct)
    {
        try
        {
            var old = await Days(db, uid).WhereLessThan("day", FirestoreAiUsage.Text(today.AddDays(1 - DaysKept)))
                .OrderBy("day").Limit(CutAtOnce).GetSnapshotAsync(ct);
            await Task.WhenAll(old.Documents.Select(d => d.Reference.DeleteAsync(cancellationToken: ct)));
        }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled) { }
    }

    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("O limite diário de IA não pôde ser conferido. Tente novamente em instantes.");
        }
    }
}
