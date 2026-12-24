using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging;
using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Services;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class FirestoreSharedMarketRepository(FirestoreDbFactory factory,
    ILogger<FirestoreSharedMarketRepository>? logger = null) : ISharedMarketRepository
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

    private static DocumentReference DailyDocument(FirestoreDb db, string symbol) =>
        db.Collection("market").Document("shared").Collection("dailyCloses")
            .Document(symbol);

    private static string NativeCurrency(string symbol) => symbol.EndsWith(".SA",StringComparison.Ordinal) ? "BRL" : "USD";

    private static bool MatchesSymbol(DocumentSnapshot doc, string symbol) =>
        doc.TryGetValue<string>("symbol", out var saved) && saved == symbol &&
        doc.TryGetValue<string>("currency", out var currency) && currency == NativeCurrency(symbol);

    private static Dictionary<DateOnly,double> DecodeCloses(DocumentSnapshot doc)
    {
        var result = new Dictionary<DateOnly,double>();
        if (!doc.ToDictionary().TryGetValue("closes",out var raw) || raw is not Dictionary<string,object> map)
            return result;
        foreach (var (key,value) in map)
        {
            var price = value switch { double d => d, long n => n, _ => 0d };
            if (price > 0 && price < (double)decimal.MaxValue &&
                DateOnly.TryParseExact(key,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day))
                result[day] = price;
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>> ReadDailyBatchAsync(
        IReadOnlyList<string> symbols, CancellationToken ct)
    {
        var result = new Dictionary<string,IReadOnlyDictionary<DateOnly,double>>();
        if (IsConfigured)
        {
            var db = factory.GetRequiredDb();
            foreach (var batch in symbols.Chunk(100))
            {
                try
                {
                    var docs = await db.GetAllSnapshotsAsync(batch.Select(s => DailyDocument(db,s)),ct);
                    foreach (var doc in docs)
                        result[doc.Id] = doc.Exists && MatchesSymbol(doc,doc.Id)
                            ? DecodeCloses(doc) : new Dictionary<DateOnly,double>();
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger?.LogWarning("Daily close batch unavailable ({FailureType}). Continuing with other batches.",
                        error.GetType().Name);
                }
            }
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<DateOnly,double>> ReadDailyClosesAsync(string symbol, CancellationToken ct)
        => (await ReadDailyBatchAsync([symbol],ct)).GetValueOrDefault(symbol) ?? new Dictionary<DateOnly,double>();

    public async Task AppendDailyClosesAsync(string symbol, IReadOnlyDictionary<DateOnly,double> closes, CancellationToken ct)
    {
        if (!IsConfigured || closes.Count == 0) return;
        try
        {
            var db = factory.GetRequiredDb();
            var doc = DailyDocument(db,symbol);
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-3)).DateTime);
            await db.RunTransactionAsync(async tx =>
            {
                var snapshot = await tx.GetSnapshotAsync(doc,ct);
                if (snapshot.Exists && (!MatchesSymbol(snapshot,symbol) || snapshot.ContainsField("revision"))) return;
                var saved = snapshot.Exists ? DecodeCloses(snapshot) : new Dictionary<DateOnly,double>();
                var missing = closes.Where(p => p.Key < today && p.Value > 0 && p.Value < (double)decimal.MaxValue &&
                        !saved.ContainsKey(p.Key))
                    .ToDictionary(p => p.Key.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),p => p.Value);
                if (missing.Count == 0) return;
                tx.Set(doc,new { symbol, currency = NativeCurrency(symbol), source = "yahoo", closes = missing,
                    updatedAt = FieldValue.ServerTimestamp },SetOptions.MergeAll);
            }, cancellationToken:ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Daily close persistence failed ({FailureType}). In-memory observations may be lost on restart.",
                error.GetType().Name);
        }
    }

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
            if (!doc.Exists || !doc.TryGetValue<string>("ticker",out var saved) || saved != ticker.Trim().ToUpperInvariant()) return null;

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
            // Interactive fallback never overwrites a verified partition.
            await db.RunTransactionAsync(async tx =>
            {
                var current = await tx.GetSnapshotAsync(docRef,ct);
                if (current.Exists && (current.ContainsField("revision") || current.GetValue<string>("ticker") != clean)) return;
                tx.Set(docRef,new { ticker = clean, monthsCount = monthlyCloses.Count,
                    closes = monthlyCloses.ToDictionary(x => x.Key,x => x.Value), updatedAt = FieldValue.ServerTimestamp },SetOptions.MergeAll);
            },cancellationToken:ct);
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
            if (e.PublicEventId != null) d["publicEventId"] = e.PublicEventId;
            d["installment"] = e.Installment;
            d["revision"] = e.Revision;
            if (e.Announcement != null) d["announcement"] = e.Announcement.Value.ToString("yyyy-MM-dd");
            if (e.RecordDate != null) d["recordDate"] = e.RecordDate.Value.ToString("yyyy-MM-dd");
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
        await docRef.SetAsync(DividendPayload(clean, events, meta), SetOptions.MergeAll, ct);
    }

    public async Task<CorporateEventsCacheDocument?> ReadDividendBaseAsync(string ticker, CancellationToken ct)
    {
        var snapshot = await CorporateEventsCollection(factory.GetRequiredDb()).Document(ticker).GetSnapshotAsync(ct);
        if (!snapshot.Exists) return null;
        var data = snapshot.ToDictionary();
        var events = ParseCorporateEvents(ticker, data);
        if (data.GetValueOrDefault("events") is not IEnumerable<object> raw || raw.Count() != events.Count ||
            snapshot.TryGetValue<int>("eventsCount", out var count) && events.Count != count ||
            events.Any(e => e.Ticker != ticker || !DateOnly.TryParseExact(e.ExDate, "yyyy-MM-dd", out _)))
            throw new DividendReconciliationException("Cache incompleto.", 409);
        return new(ticker, events, snapshot.UpdateTime!.Value.ToDateTimeOffset().ToString("O"),
            data.GetValueOrDefault("chosenSource")?.ToString(), null, data.GetValueOrDefault("chosenAt")?.ToString(),
            snapshot.UpdateTime.ToString());
    }

    private DocumentReference ReviewRef(string ticker, string version) =>
        CorporateEventsCollection(factory.GetRequiredDb()).Document(ticker).Collection("reviews").Document(version);

    public async Task StageDividendAsync(DividendReview review, CancellationToken ct)
    {
        var serialized = System.Text.Json.JsonSerializer.Serialize(review);
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > 850000)
            throw new DividendReconciliationException("Prévia acima do tamanho seguro.", 409);
        await ReviewRef(review.Preview.Ticker, review.Preview.Version!).CreateAsync(new { review = serialized }, ct);
    }

    public Task<DividendReconciliationConfirmResult> PublishDividendAsync(string ticker, string source, string actor,
        string version, string key, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var reference = ReviewRef(ticker, version);
        var cache = CorporateEventsCollection(db).Document(ticker);
        var operation = cache.Collection("confirmations").Document(key);
        return db.RunTransactionAsync(async tx =>
        {
            var stored = await tx.GetSnapshotAsync(reference, ct);
            if (!stored.Exists) throw new DividendReconciliationException("Prévia inexistente.", 409);
            var review = System.Text.Json.JsonSerializer.Deserialize<DividendReview>(stored.GetValue<string>("review"))!;
            var current = await tx.GetSnapshotAsync(cache, ct);
            var prior = await tx.GetSnapshotAsync(operation, ct);
            var result = review.Validate(ticker, source, actor, version, key,
                current.Exists ? current.UpdateTime.ToString()! : "absent", clock());
            if (prior.Exists && prior.GetValue<string>("version") != version)
                throw new DividendReconciliationException("Chave já utilizada.", 409);
            if (result.Replayed) return result;
            var stamp = result.Cache.ChosenAt!;
            if (current.Exists && current.TryGetValue<string>("chosenBy", out var previousActor))
                tx.Update(reference, "previousActor", previousActor);
            tx.Create(operation, new { version, actor, source, stamp });
            tx.Update(reference, "review", System.Text.Json.JsonSerializer.Serialize(review with { Key = key, AppliedAt = stamp }));
            tx.Set(cache, DividendPayload(ticker, result.Cache.Events, new(source, actor, stamp)), SetOptions.MergeAll);
            return result;
        }, cancellationToken: ct);
    }

    // Operator-only recovery. Never expose an unconditional cache replacement.
    internal Task RestoreDividendWindowAsync(string ticker, string version, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var cache = CorporateEventsCollection(db).Document(ticker);
        var reference = ReviewRef(ticker, version);
        return db.RunTransactionAsync(async tx =>
        {
            var stored = await tx.GetSnapshotAsync(reference, ct);
            var current = await tx.GetSnapshotAsync(cache, ct);
            if (!stored.Exists || !current.Exists) throw new DividendReconciliationException("Versão ausente.", 409);
            var review = System.Text.Json.JsonSerializer.Deserialize<DividendReview>(stored.GetValue<string>("review"))!;
            var preview = review.Preview;
            bool Inside(ServerCorporateEvent e) => e.Kind.ToLowerInvariant() is "dividend" or "jcp" &&
                string.CompareOrdinal(e.ExDate, preview.WindowStart) >= 0 && string.CompareOrdinal(e.ExDate, preview.WindowEnd) <= 0;
            var events = ParseCorporateEvents(ticker, current.ToDictionary());
            if (review.AppliedAt == null || stored.ContainsField("restoredAt") ||
                !current.TryGetValue<string>("chosenAt", out var applied) || applied != review.AppliedAt ||
                events.Count != current.GetValue<int>("eventsCount") ||
                !events.Where(Inside).SequenceEqual(preview.ProposedEvents.Where(Inside)))
                throw new DividendReconciliationException("Janela alterada. Restauração recusada.", 409);
            var before = review.Before;
            var restored = events.Where(e => !Inside(e)).Concat((before?.Events ?? []).Where(Inside))
                .OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList();
            tx.Set(cache, DividendPayload(ticker, restored, new(before?.ChosenSource, stored.TryGetValue<string>("previousActor", out var previousActor) ? previousActor : null, before?.ChosenAt)), SetOptions.MergeAll);
            tx.Update(reference, "restoredAt", FieldValue.ServerTimestamp);
        }, cancellationToken: ct);
    }

    public Task PublishOfficialEventsAsync(string ticker,IReadOnlyList<ServerCorporateEvent> events,string? revision,CorporateEventsCacheWriteMeta? meta,CancellationToken ct) =>
        PublishEventsAsync(factory.GetRequiredDb(),ticker,events,revision,ct,meta);

    public static Task PublishEventsAsync(FirestoreDb db,string ticker,IReadOnlyList<ServerCorporateEvent> events,string? revision,CancellationToken ct,CorporateEventsCacheWriteMeta? meta = null)
    {
        var reference = db.Collection("market").Document("shared").Collection("corporateEvents").Document(ticker);
        return db.RunTransactionAsync(async tx =>
        {
            var current = await tx.GetSnapshotAsync(reference,ct);
            if ((current.Exists ? current.UpdateTime.ToString() : null) != revision)
                throw new InvalidOperationException("Cache alterado.");
            tx.Set(reference,DividendPayload(ticker,events,meta),SetOptions.MergeAll);
        },cancellationToken:ct);
    }

    private static Dictionary<string, object> DividendPayload(string clean, IReadOnlyList<ServerCorporateEvent> events, CorporateEventsCacheWriteMeta? meta)
    {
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
            if (e.PublicEventId != null) d["publicEventId"] = e.PublicEventId;
            d["installment"] = e.Installment;
            d["revision"] = e.Revision;
            if (e.Announcement != null) d["announcement"] = e.Announcement.Value.ToString("yyyy-MM-dd");
            if (e.RecordDate != null) d["recordDate"] = e.RecordDate.Value.ToString("yyyy-MM-dd");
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

        return payload;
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
                Label: m.TryGetValue("label", out var lv) ? lv?.ToString() ?? "Provento" : "Provento",
                PublicEventId: m.GetValueOrDefault("publicEventId")?.ToString(),
                Installment: m.GetValueOrDefault("installment")?.ToString() ?? "1",
                Revision: Convert.ToInt32(m.GetValueOrDefault("revision") ?? 1),
                Announcement: DateOnly.TryParseExact(m.GetValueOrDefault("announcement")?.ToString(),"yyyy-MM-dd",out var announced) ? announced : null,
                RecordDate: DateOnly.TryParseExact(m.GetValueOrDefault("recordDate")?.ToString(),"yyyy-MM-dd",out var recordDay) ? recordDay : null));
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
