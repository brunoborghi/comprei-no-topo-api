using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Analytics;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Configuration;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

// The workflow credential proves one invocation. The reservation protects a logical
// version across invocations, attempts, lost responses and replacement instances.
public sealed class JobReservations(FirestoreDbFactory factory, IConfiguration config)
{
    public const int MaxAttempts = 3;
    /// The whole process writes nothing of the domain.
    internal bool Rehearsal => config["Jobs:Role"] == "rehearsal";
    private static DocumentReference Control(FirestoreDb db) => db.Document("jobControl/schedule");
    private static DocumentReference Slot(FirestoreDb db, string id) => db.Collection("jobSlots").Document(id);
    private static DocumentReference Run(FirestoreDb db, string id) => db.Collection("jobRuns").Document(id);

    private static (string Role, long Generation) Active(DocumentSnapshot control) => control.Exists
        ? (control.GetValue<string>("source"), control.GetValue<long>("generation"))
        : ("compatibility", 0L);

    // Operator-only entry point. Neither a request body nor an HTTP header can choose the writer.
    public Task SwitchAsync(string expected, string next, CancellationToken ct)
    {
        if ((expected, next) is not (("worker" or "compatibility", "drained") or ("drained", "worker" or "compatibility")))
            throw new InvalidOperationException("Drene a origem ativa antes de escolher outro executor.");
        var db = factory.GetRequiredDb();
        return db.RunContendedAsync(async tx =>
        {
            var (source, generation) = Active(await tx.GetSnapshotAsync(Control(db), ct));
            if (source != expected) throw new JobUnavailableException();
            tx.Set(Control(db), new { source = next, generation = checked(generation + 1), updatedAt = FieldValue.ServerTimestamp });
        }, cancellationToken: ct);
    }

    /// Keep is for how long the run is worth keeping once its version cannot be asked for again. Without it the run has no expiry.
    /// The removal is the TTL policy of the field expiresAt, in the database.
    public Task<JobLease> ReserveAsync(string identity, string version, TimeSpan ttl, CancellationToken ct, TimeSpan? keep = null)
    {
        var role = config["Jobs:Role"] ?? "compatibility";
        if (role is not ("worker" or "compatibility" or "rehearsal") || ttl <= TimeSpan.Zero ||
            ttl > TimeSpan.FromMinutes(10) || string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(version))
            throw new JobUnavailableException();
        var db = factory.GetRequiredDb();
        var slot = Slot(db, JobLease.Digest((role == "rehearsal" ? "preview/" : "live/") + identity));
        var run = Run(db, JobLease.Digest(slot.Id + "/" + version));
        return db.RunContendedAsync(async tx =>
        {
            var snapshots = await tx.GetAllSnapshotsAsync([Control(db), slot, run], ct);
            var (source, generation) = Active(snapshots[0]);
            if (role != source && role != "rehearsal") throw new JobUnavailableException();
            var current = snapshots[1];
            var saved = snapshots[2];
            var now = current.ReadTime.ToDateTimeOffset();
            var cursor = saved.Exists ? saved.GetValue<List<string>>("cursor").ToHashSet(StringComparer.Ordinal) : [];
            var attempt = saved.Exists ? saved.GetValue<int>("attempt") : 0;
            if (saved.Exists && saved.GetValue<string>("status") == "completed")
                return new JobLease(slot.Id, run.Id, role, generation, "", attempt, now, cursor, saved.GetValue<string>("receipt"));
            if (current.Exists && current.GetValue<long>("generation") == generation &&
                current.GetValue<Timestamp>("until").ToDateTimeOffset() > now || attempt >= MaxAttempts)
                throw new JobUnavailableException();

            var token = Guid.NewGuid().ToString("N");
            var until = now.Add(ttl);
            tx.Set(slot, new { generation, token, until = until.UtcDateTime, run = run.Id }, SetOptions.MergeAll);
            var record = new Dictionary<string, object>
            {
                ["role"] = role,
                ["generation"] = generation,
                ["token"] = token,
                ["attempt"] = ++attempt,
                ["status"] = "running",
                ["cursor"] = cursor.ToArray(),
                ["version"] = JobLease.Digest(version),
                ["startedAt"] = FieldValue.ServerTimestamp,
                ["deadline"] = until.UtcDateTime
            };
            if (keep is { } kept) record["expiresAt"] = now.Add(kept).UtcDateTime;
            tx.Set(run, record);
            return new JobLease(slot.Id, run.Id, role, generation, token, attempt, until, cursor);
        }, cancellationToken: ct);
    }

    // Must be read inside the same transaction as every effect. On contention
    // Firestore reruns this check against the new generation and fencing token.
    internal static async Task<DocumentSnapshot> CheckAsync(Transaction tx, FirestoreDb db, JobLease lease, CancellationToken ct)
    {
        var snapshots = await tx.GetAllSnapshotsAsync([Control(db), Slot(db, lease.Slot), Run(db, lease.Run)], ct);
        var (source, generation) = Active(snapshots[0]);
        var slot = snapshots[1];
        var run = snapshots[2];
        if (!slot.Exists || !run.Exists || generation != lease.Generation || !lease.Rehearsal && source != lease.Role ||
            slot.GetValue<long>("generation") != generation || slot.GetValue<string>("run") != lease.Run ||
            slot.GetValue<string>("token") != lease.Token || run.GetValue<string>("token") != lease.Token ||
            run.GetValue<string>("status") != "running" || slot.ReadTime.CompareTo(slot.GetValue<Timestamp>("until")) >= 0 ||
            DateTimeOffset.UtcNow >= lease.Until)
            throw new JobUnavailableException();
        return run;
    }

    // Called after all reads and immediately before staging changes. Mark the
    // step even on a rehearsal, but never write domain data in that mode.
    public static async Task<bool> StageAsync(Transaction tx, FirestoreDb db, JobPublication publication, CancellationToken ct)
    {
        var run = await CheckAsync(tx, db, publication.Lease, ct);
        if (run.GetValue<List<string>>("cursor").Contains(publication.Id)) return false;
        tx.Update(run.Reference, "cursor", FieldValue.ArrayUnion(publication.Id));
        return !publication.Lease.Rehearsal;
    }

    public Task FinishAsync(JobLease lease, bool success, string receipt, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        return db.RunContendedAsync(async tx =>
        {
            var run = await CheckAsync(tx, db, lease, ct);
            tx.Update(run.Reference, new Dictionary<string, object>
            {
                ["status"] = success ? "completed" : "failed",
                ["receipt"] = success ? receipt : "",
                ["finishedAt"] = FieldValue.ServerTimestamp
            });
            tx.Update(Slot(db, lease.Slot), "until", DateTime.UnixEpoch);
        }, cancellationToken: ct);
    }

    public async Task<T> RunAsync<T>(string identity, string version, TimeSpan ttl,
        Func<JobLease, CancellationToken, Task<T>> execute, Func<T, bool> succeeded, CancellationToken ct, TimeSpan? keep = null)
    {
        var round = JobRound.Current;
        JobLease lease;
        try { lease = await ReserveAsync(identity, version, ttl, ct, keep); }
        catch (JobUnavailableException)
        {
            round?.Incomplete();
            throw;
        }
        if (lease.Receipt is { } saved) return JsonSerializer.Deserialize<T>(saved, JsonSerializerOptions.Web)!;
        round?.Started();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var requests = JobProviderHandler.Begin();
        var remaining = lease.Until - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new JobUnavailableException();
        deadline.CancelAfter(remaining > TimeSpan.FromSeconds(2) ? remaining - TimeSpan.FromSeconds(2) : remaining);
        T result;
        try
        {
            result = await execute(lease, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await FinishAsync(lease, false, "", cleanup.Token); }
            catch (Exception) { /* Expiry also releases an abandoned attempt. */ }
            throw;
        }
        var whole = succeeded(result);
        await FinishAsync(lease, whole, JsonSerializer.Serialize(result, JsonSerializerOptions.Web), ct);
        round?.Concluded(whole);
        return result;
    }
}
