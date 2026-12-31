using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using Google.Cloud.Firestore;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class FirestoreSettingsStore : ISettingsStore
{
    // The settings are also built in the probe, for the limiter, and the probe goes without Firestore. Only a read needs it.
    private readonly Lazy<FirestoreDbFactory> _factory;

    public FirestoreSettingsStore(IServiceProvider services) => _factory = new(services.GetRequiredService<FirestoreDbFactory>);

    internal FirestoreSettingsStore(FirestoreDbFactory factory) => _factory = new(factory);

    internal const int HistoryKept = 200;
    private const string OldMaintenance = "maintenanceMode", Maintenance = "flags.maintenance";

    public bool IsConfigured => _factory.Value.IsConfigured;

    private static DocumentReference Document(FirestoreDb db) => db.Collection("system").Document("config");

    private static DocumentReference Entry(DocumentReference config, int revision) =>
        config.Collection("revisions").Document(revision.ToString(CultureInfo.InvariantCulture));

    public Task<StoredSettings> ReadAsync(CancellationToken ct) => Guard(async db =>
    {
        var found = await Document(db).GetSnapshotAsync(ct);
        return Parse(found.Exists ? found.ToDictionary() : null);
    });

    public Task<StoredSettings?> SaveAsync(StoredSettings next, SettingsRevision revision, CancellationToken ct) => Guard(db =>
        db.RunContendedAsync(async tx =>
        {
            var config = Document(db);
            var found = await tx.GetSnapshotAsync(config, ct);
            if (Parse(found.Exists ? found.ToDictionary() : null).Revision != next.Revision - 1) return null;
            // The value of the old field came in Values when it was still in use, so the field can go.
            tx.Set(config, new Dictionary<string, object>
            {
                ["schemaVersion"] = "2",
                ["revision"] = next.Revision,
                ["values"] = next.Values.ToDictionary(v => v.Key, v => Plain(v.Value)!),
                ["stamps"] = next.Stamps.ToDictionary(s => s.Key, s => new Dictionary<string, object?>
                {
                    ["updatedBy"] = s.Value.UpdatedBy,
                    ["updatedAt"] = Timestamp.FromDateTimeOffset(s.Value.UpdatedAt)
                }),
                ["updatedBy"] = revision.UpdatedBy!,
                ["updatedAt"] = FieldValue.ServerTimestamp,
                [OldMaintenance] = FieldValue.Delete
            }, SetOptions.MergeFields("schemaVersion", "revision", "values", "stamps", "updatedBy", "updatedAt", OldMaintenance));
            tx.Set(Entry(config, next.Revision), new Dictionary<string, object?>
            {
                ["revision"] = next.Revision,
                ["updatedBy"] = revision.UpdatedBy,
                ["updatedAt"] = revision.UpdatedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null,
                ["changes"] = revision.Changes.Select(c => new Dictionary<string, object?>
                {
                    ["key"] = c.Key,
                    ["before"] = Plain(c.Before),
                    ["after"] = Plain(c.After)
                }).ToArray()
            });
            // One comes in and one goes out, so the history never passes the limit.
            if (next.Revision > HistoryKept) tx.Delete(Entry(config, next.Revision - HistoryKept));
            return next;
        }, ct));

    public Task<IReadOnlyList<SettingsRevision>> HistoryAsync(int limit, CancellationToken ct) => Guard<IReadOnlyList<SettingsRevision>>(async db =>
        [.. (await Document(db).Collection("revisions").OrderByDescending("revision").Limit(limit).GetSnapshotAsync(ct)).Documents.Select(d =>
        {
            var data = d.ToDictionary();
            return new SettingsRevision(Number(data, "revision"), data.GetValueOrDefault("updatedBy") as string, Instant(data),
                [.. (data.GetValueOrDefault("changes") as List<object> ?? []).OfType<Dictionary<string, object>>()
                    .Select(c => new SettingChange(c.GetValueOrDefault("key") as string ?? "", Raw(c.GetValueOrDefault("before")), Raw(c.GetValueOrDefault("after"))))]);
        })]);

    internal static StoredSettings Parse(IReadOnlyDictionary<string, object>? data)
    {
        if (data is null) return StoredSettings.Empty;
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in data.GetValueOrDefault("values") as Dictionary<string, object> ?? [])
            // A value of another kind is kept as it is: the catalog refuses it when it is read.
            values[key] = Raw(value) ?? "";
        if (data.GetValueOrDefault(OldMaintenance) is bool old) values.TryAdd(Maintenance, old);
        return new(Number(data, "revision"), values, (data.GetValueOrDefault("stamps") as Dictionary<string, object> ?? [])
            .Where(s => s.Value is Dictionary<string, object>).Select(s => (s.Key, Data: (Dictionary<string, object>)s.Value))
            .Where(s => Instant(s.Data) is not null)
            .ToDictionary(s => s.Key, s => new SettingStamp(s.Data.GetValueOrDefault("updatedBy") as string, Instant(s.Data)!.Value)));
    }

    private static int Number(IReadOnlyDictionary<string, object> data, string name) =>
        data.GetValueOrDefault(name) is long number and >= 0 and <= int.MaxValue ? (int)number : 0;

    private static DateTimeOffset? Instant(IReadOnlyDictionary<string, object> data) =>
        data.GetValueOrDefault("updatedAt") is Timestamp at ? at.ToDateTimeOffset() : null;

    private static object? Raw(object? value) => value switch
    {
        long number => (decimal)number,
        double number => Math.Abs(number) < 1e15 ? (decimal)number : null,
        List<object> items => items.Select(i => Raw(i) ?? "").ToArray(),
        _ => value
    };

    private static object? Plain(object? value) => value switch
    {
        decimal number => number == decimal.Truncate(number) ? (long)number : (double)number,
        IEnumerable<object> items => items.Select(Plain).ToArray(),
        _ => value
    };

    private async Task<T> Guard<T>(Func<FirestoreDb, Task<T>> action)
    {
        try { return await action(_factory.Value.GetRequiredDb()); }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("A configuração não pôde ser lida ou gravada. Tente novamente em instantes.");
        }
    }
}
