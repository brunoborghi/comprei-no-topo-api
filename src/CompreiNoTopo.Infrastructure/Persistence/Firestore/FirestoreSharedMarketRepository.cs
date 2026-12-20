using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class FirestoreSharedMarketRepository(FirestoreDbFactory factory) : ISharedMarketRepository
{
    public bool IsConfigured => factory.IsConfigured;

    private CollectionReference SnapshotsCollection(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("snapshots");

    private CollectionReference CatalogCollection(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("catalog");

    public async Task<SharedMarketSnapshot?> GetSnapshotAsync(string snapshotKey, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var doc = await SnapshotsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(snapshotKey)).GetSnapshotAsync(ct);
        if (!doc.Exists) return null;
        return MapSnapshot(doc);
    }

    public async Task<IReadOnlyList<SharedMarketSnapshot>> ListSnapshotsAsync(CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var snap = await SnapshotsCollection(db).Limit(20).GetSnapshotAsync(ct);
        return snap.Documents.Select(MapSnapshot).ToList();
    }

    public async Task SaveSnapshotAsync(SharedMarketSnapshot snapshot, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var docRef = SnapshotsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(snapshot.SnapshotKey));
        var payload = new Dictionary<string, object>
        {
            ["snapshotKey"] = snapshot.SnapshotKey,
            ["source"] = snapshot.Source,
            ["summary"] = snapshot.Summary,
            ["recordCount"] = snapshot.RecordCount,
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (!string.IsNullOrWhiteSpace(snapshot.UpdatedBy))
        {
            payload["updatedBy"] = snapshot.UpdatedBy;
        }
        await docRef.SetAsync(payload, SetOptions.MergeAll, ct);
    }

    public async Task UpsertCatalogEntryAsync(SharedCatalogEntry entry, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var ticker = entry.Ticker.Trim().ToUpperInvariant();
        var docRef = CatalogCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(ticker));
        var payload = new Dictionary<string, object>
        {
            ["ticker"] = ticker,
            ["name"] = entry.Name.Trim(),
            ["assetClass"] = entry.AssetClass.Trim(),
            ["sector"] = entry.Sector.Trim(),
            ["currency"] = entry.Currency.Trim().ToUpperInvariant(),
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (!string.IsNullOrWhiteSpace(entry.UpdatedBy))
        {
            payload["updatedBy"] = entry.UpdatedBy;
        }
        await docRef.SetAsync(payload, SetOptions.MergeAll, ct);
    }

    public async Task<SystemConfigSnapshot?> GetSystemConfigAsync(CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var doc = await db.Collection("system").Document("config").GetSnapshotAsync(ct);
        if (!doc.Exists) return null;
        var data = doc.ToDictionary();
        return new SystemConfigSnapshot(
            SchemaVersion: data.TryGetValue("schemaVersion", out var v) ? v?.ToString() ?? "1.3.0" : "1.3.0",
            MaintenanceMode: data.TryGetValue("maintenanceMode", out var m) && m is bool b && b,
            UpdatedBy: data.TryGetValue("updatedBy", out var u) ? u?.ToString() : null,
            UpdatedAt: data.TryGetValue("updatedAt", out var ts) && ts is Timestamp t ? t.ToDateTimeOffset().ToString("O") : DateTimeOffset.UtcNow.ToString("O"));
    }

    private static SharedMarketSnapshot MapSnapshot(DocumentSnapshot doc)
    {
        var data = doc.ToDictionary();
        var summary = new Dictionary<string, object?>();
        if (data.TryGetValue("summary", out var raw) && raw is Dictionary<string, object> rawMap)
        {
            foreach (var (k, v) in rawMap) summary[k] = v;
        }

        return new SharedMarketSnapshot(
            SnapshotKey: data.TryGetValue("snapshotKey", out var sk) ? sk?.ToString() ?? doc.Id : doc.Id,
            Source: data.TryGetValue("source", out var src) ? src?.ToString() ?? "reference" : "reference",
            Summary: summary,
            RecordCount: data.TryGetValue("recordCount", out var rc) ? Convert.ToInt32(rc) : 0,
            UpdatedBy: data.TryGetValue("updatedBy", out var ub) ? ub?.ToString() : null,
            UpdatedAt: data.TryGetValue("updatedAt", out var ts) && ts is Timestamp t ? t.ToDateTimeOffset().ToString("O") : DateTimeOffset.UtcNow.ToString("O"));
    }
}
