using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Services;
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

    private CollectionReference CorporateEventsCollection(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("corporateEvents");

    private CollectionReference MonthlyClosesCollection(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("monthlyCloses");

    public async Task<IReadOnlyDictionary<string, double>?> GetCachedMonthlyClosesAsync(
        string ticker,
        TimeSpan maxAge,
        CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker)) return null;
        try
        {
            var db = factory.GetRequiredDb();
            var doc = await MonthlyClosesCollection(db)
                .Document(PortfolioConsolidationEngine.SanitizeDocId(ticker.Trim().ToUpperInvariant()))
                .GetSnapshotAsync(ct);
            if (!doc.Exists) return null;

            var data = doc.ToDictionary();
            if (data.TryGetValue("updatedAt", out var tsObj) && tsObj is Timestamp ts &&
                DateTimeOffset.UtcNow - ts.ToDateTimeOffset() > maxAge)
            {
                return null;
            }

            if (!data.TryGetValue("closes", out var raw) || raw is not Dictionary<string, object> map) return null;
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (k, v) in map)
            {
                var d = v switch { double dd => dd, long l => l, int i => i, float f => f, decimal m => (double)m, _ => 0.0 };
                if (d > 0) result[k] = d;
            }
            return result.Count > 0 ? result : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveCachedMonthlyClosesAsync(
        string ticker,
        IReadOnlyDictionary<string, double> monthlyCloses,
        CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker) || monthlyCloses.Count == 0) return;
        try
        {
            var db = factory.GetRequiredDb();
            var clean = ticker.Trim().ToUpperInvariant();
            var docRef = MonthlyClosesCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
            var closes = monthlyCloses.ToDictionary(kv => kv.Key, kv => (object)kv.Value, StringComparer.Ordinal);
            await docRef.SetAsync(new Dictionary<string, object>
            {
                ["ticker"] = clean,
                ["monthsCount"] = closes.Count,
                ["closes"] = closes,
                ["updatedAt"] = FieldValue.ServerTimestamp
            }, SetOptions.MergeAll, ct);
        }
        catch
        {
            // Non-blocking cache write
        }
    }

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

    public async Task<List<ServerCorporateEvent>?> GetCachedCorporateEventsAsync(
        string ticker,
        TimeSpan maxAge,
        CancellationToken ct)
    {
        var document = await GetCorporateEventsCacheDocumentAsync(ticker, ct);
        if (document is null) return null;
        if (CorporateEventsCachePolicy.IsExpired(document.UpdatedAt, maxAge, DateTimeOffset.UtcNow))
        {
            return null;
        }

        return document.Events.Count > 0 ? document.Events.ToList() : null;
    }

    public async Task<CorporateEventsCacheDocument?> GetCorporateEventsCacheDocumentAsync(
        string ticker,
        CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker)) return null;
        try
        {
            var db = factory.GetRequiredDb();
            var clean = ticker.Trim().ToUpperInvariant();
            var doc = await CorporateEventsCollection(db)
                .Document(PortfolioConsolidationEngine.SanitizeDocId(clean))
                .GetSnapshotAsync(ct);
            if (!doc.Exists) return null;

            var data = doc.ToDictionary();
            var events = ParseCorporateEvents(clean, data);
            string? updatedAt = null;
            if (data.TryGetValue("updatedAt", out var tsObj) && tsObj is Timestamp ts)
            {
                updatedAt = ts.ToDateTimeOffset().ToString("O");
            }

            return new CorporateEventsCacheDocument(
                Ticker: clean,
                Events: events,
                UpdatedAt: updatedAt,
                ChosenSource: data.TryGetValue("chosenSource", out var cs) ? cs?.ToString() : null,
                ChosenBy: data.TryGetValue("chosenBy", out var cb) ? cb?.ToString() : null,
                ChosenAt: data.TryGetValue("chosenAt", out var ca) ? ca?.ToString() : null);
        }
        catch
        {
            return null;
        }
    }

    public Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct) =>
        SaveCachedCorporateEventsAsync(ticker, events, ct, meta: null);

    public async Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker)) return;
        try
        {
            var db = factory.GetRequiredDb();
            var clean = ticker.Trim().ToUpperInvariant();
            var docRef = CorporateEventsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
            var serialized = events.Take(250).Select(e =>
            {
                var d = new Dictionary<string, object>
                {
                    ["id"] = e.Id,
                    ["ticker"] = e.Ticker,
                    ["kind"] = e.Kind,
                    ["exDate"] = e.ExDate,
                    ["currency"] = e.Currency,
                    ["source"] = e.Source,
                    ["label"] = e.Label
                };
                if (!string.IsNullOrWhiteSpace(e.PaymentDate)) d["paymentDate"] = e.PaymentDate;
                if (e.AmountPerShare.HasValue) d["amountPerShare"] = e.AmountPerShare.Value;
                if (e.Numerator.HasValue) d["numerator"] = e.Numerator.Value;
                if (e.Denominator.HasValue) d["denominator"] = e.Denominator.Value;
                if (!string.IsNullOrWhiteSpace(e.SplitRatio)) d["splitRatio"] = e.SplitRatio;
                return d;
            }).ToList();

            var payload = new Dictionary<string, object>
            {
                ["ticker"] = clean,
                ["eventsCount"] = serialized.Count,
                ["events"] = serialized,
                ["updatedAt"] = FieldValue.ServerTimestamp
            };
            if (meta is not null)
            {
                payload["chosenSource"] = meta.ChosenSource ?? string.Empty;
                payload["chosenBy"] = meta.ChosenBy ?? string.Empty;
                payload["chosenAt"] = meta.ChosenAt ?? string.Empty;
            }

            await docRef.SetAsync(payload, SetOptions.MergeAll, ct);
        }
        catch
        {
            // Non-blocking cache write
        }
    }

    public async Task ReplaceCorporateEventsCacheDocumentAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CorporateEventsCacheWriteMeta? meta,
        CancellationToken ct)
    {
        if (!IsConfigured)
        {
            throw new FirestoreUnavailableException("Firestore compartilhado indisponível para gravar o cache de proventos.");
        }

        if (string.IsNullOrWhiteSpace(ticker))
        {
            throw new ArgumentException("Ticker obrigatório.", nameof(ticker));
        }

        var db = factory.GetRequiredDb();
        var clean = ticker.Trim().ToUpperInvariant();
        var docRef = CorporateEventsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
        var serialized = events.Select(e =>
        {
            var d = new Dictionary<string, object>
            {
                ["id"] = e.Id,
                ["ticker"] = e.Ticker,
                ["kind"] = e.Kind,
                ["exDate"] = e.ExDate,
                ["currency"] = e.Currency,
                ["source"] = e.Source,
                ["label"] = e.Label
            };
            if (!string.IsNullOrWhiteSpace(e.PaymentDate)) d["paymentDate"] = e.PaymentDate;
            if (e.AmountPerShare.HasValue) d["amountPerShare"] = e.AmountPerShare.Value;
            if (e.Numerator.HasValue) d["numerator"] = e.Numerator.Value;
            if (e.Denominator.HasValue) d["denominator"] = e.Denominator.Value;
            if (!string.IsNullOrWhiteSpace(e.SplitRatio)) d["splitRatio"] = e.SplitRatio;
            return d;
        }).ToList();

        var payload = new Dictionary<string, object>
        {
            ["ticker"] = clean,
            ["eventsCount"] = serialized.Count,
            ["events"] = serialized,
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (meta is not null)
        {
            payload["chosenSource"] = meta.ChosenSource ?? string.Empty;
            payload["chosenBy"] = meta.ChosenBy ?? string.Empty;
            payload["chosenAt"] = meta.ChosenAt ?? string.Empty;
        }

        await docRef.SetAsync(payload, SetOptions.MergeAll, ct);
    }

    private static List<ServerCorporateEvent> ParseCorporateEvents(string ticker, Dictionary<string, object> data)
    {
        if (!data.TryGetValue("events", out var rawList) || rawList is not IEnumerable<object> items)
            return [];

        var list = new List<ServerCorporateEvent>();
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object> m) continue;
            var id = m.TryGetValue("id", out var idv) ? idv?.ToString() ?? string.Empty : string.Empty;
            var tk = m.TryGetValue("ticker", out var tkv) ? tkv?.ToString() ?? ticker : ticker;
            var kind = m.TryGetValue("kind", out var kv) ? kv?.ToString() ?? "dividend" : "dividend";
            var exDate = m.TryGetValue("exDate", out var ev) ? ev?.ToString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(exDate)) continue;

            list.Add(new ServerCorporateEvent(
                Id: string.IsNullOrWhiteSpace(id) ? $"{tk}_{kind}_{exDate}" : id,
                Ticker: tk,
                Kind: kind,
                ExDate: exDate,
                PaymentDate: m.TryGetValue("paymentDate", out var pv) ? pv?.ToString() : null,
                AmountPerShare: TryConvertDouble(m, "amountPerShare"),
                Numerator: TryConvertDouble(m, "numerator"),
                Denominator: TryConvertDouble(m, "denominator"),
                SplitRatio: m.TryGetValue("splitRatio", out var rv) ? rv?.ToString() : null,
                Currency: m.TryGetValue("currency", out var cv) ? cv?.ToString() ?? "BRL" : "BRL",
                Source: m.TryGetValue("source", out var sv) ? sv?.ToString() ?? "firestore_cache" : "firestore_cache",
                Label: m.TryGetValue("label", out var lv) ? lv?.ToString() ?? "Provento" : "Provento"));
        }

        return list;
    }

    private static double? TryConvertDouble(Dictionary<string, object> m, string key)
    {
        if (!m.TryGetValue(key, out var v) || v is null) return null;
        return v switch
        {
            double d => d,
            float f => f,
            long l => l,
            int i => i,
            decimal dec => (double)dec,
            _ => null
        };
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
