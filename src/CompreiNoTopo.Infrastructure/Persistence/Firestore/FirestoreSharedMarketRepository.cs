using System.Globalization;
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

    private CollectionReference DailyClosesCollection(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("dailyCloses");

    // Each close also has its index entries, which count for the size of a commit.
    private const int DailyClosesPerBatch = 10_000;

    public async Task<IReadOnlyDictionary<string, DailyCloses>> GetDailyClosesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct)
    {
        if (symbols.Count == 0) return new Dictionary<string, DailyCloses>();
        var db = factory.GetRequiredDb();
        var found = await db.GetAllSnapshotsAsync(symbols.Distinct().Select(DailyClosesCollection(db).Document), ct);
        return found.Where(d => d.Exists).Select(d => ParseDailyCloses(d.Id, d.ToDictionary())).OfType<DailyCloses>()
            .ToDictionary(d => d.Symbol, StringComparer.Ordinal);
    }

    public async Task SaveDailyClosesAsync(IReadOnlyCollection<DailyCloses> documents, CancellationToken ct)
    {
        if (documents.Count == 0) return;
        var db = factory.GetRequiredDb();
        var batch = db.StartBatch();
        var closes = 0;
        foreach (var document in documents)
        {
            var size = document.Closes.Count + (document.Adjusted?.Count ?? 0);
            if (closes > 0 && closes + size > DailyClosesPerBatch)
            {
                await batch.CommitAsync(ct);
                (batch, closes) = (db.StartBatch(), 0);
            }
            // Replaced, not merged: a day the source took back does not stay.
            batch.Set(DailyClosesCollection(db).Document(document.Symbol), DailyClosesPayload(document));
            closes += size;
        }
        await batch.CommitAsync(ct);
    }

    internal static Dictionary<string, object> DailyClosesPayload(DailyCloses document)
    {
        static Dictionary<string, double> ByDay(IReadOnlyDictionary<DateOnly, double> closes) =>
            closes.ToDictionary(c => c.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), c => c.Value);
        var payload = new Dictionary<string, object>
        {
            ["symbol"] = document.Symbol,
            ["currency"] = document.Currency,
            ["source"] = document.Source,
            ["closes"] = ByDay(document.Closes),
            ["updatedAt"] = FieldValue.ServerTimestamp
        };
        if (document.Adjusted is { } adjusted) payload["adjusted"] = ByDay(adjusted);
        return payload;
    }

    /// Null when the document is not of this symbol or has no map of closes.
    internal static DailyCloses? ParseDailyCloses(string symbol, IReadOnlyDictionary<string, object> data)
    {
        if (data.GetValueOrDefault("symbol") as string != symbol || data.GetValueOrDefault("currency") is not string currency ||
            data.GetValueOrDefault("source") is not string source || data.GetValueOrDefault("closes") is not Dictionary<string, object> raw) return null;
        static Dictionary<DateOnly, double> ByDay(Dictionary<string, object> map)
        {
            var closes = new Dictionary<DateOnly, double>();
            foreach (var (key, value) in map)
            {
                var close = value switch { double d => d, long l => l, _ => 0 };
                if (close > 0 && double.IsFinite(close) &&
                    DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) closes[day] = close;
            }
            return closes;
        }
        return new(symbol, currency, source, ByDay(raw)) { Adjusted = data.GetValueOrDefault("adjusted") is Dictionary<string, object> adjusted ? ByDay(adjusted) : null };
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
            if (!doc.Exists || !doc.TryGetValue<string>("ticker", out var saved) || saved != ticker.Trim().ToUpperInvariant()) return null;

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

    /// Only these two fields: the official series, its revision and its date stay as they are.
    public async Task<bool> SaveBrapiMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthly, CancellationToken ct)
    {
        var reference = MonthlyClosesCollection(factory.GetRequiredDb()).Document(PortfolioConsolidationEngine.SanitizeDocId(ticker));
        var stored = await reference.GetSnapshotAsync(ct);
        if (!stored.Exists || !stored.TryGetValue<string>("ticker", out var owner) || owner != ticker) return false;
        var before = stored.TryGetValue<Dictionary<string, double>>(ClosesComparisonReader.Field, out var kept) ? kept : null;
        if (before is not null && before.Count == monthly.Count && monthly.All(m => before.TryGetValue(m.Key, out var old) && old == m.Value)) return true;
        var update = new Dictionary<string, object> { [ClosesComparisonReader.Field] = monthly.ToDictionary(m => m.Key, m => m.Value) };
        if (!stored.ContainsField(ClosesComparisonReader.Since)) update[ClosesComparisonReader.Since] = FieldValue.ServerTimestamp;
        await reference.UpdateAsync(update, cancellationToken: ct);
        return true;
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
            await db.RunContendedAsync(async tx =>
            {
                var current = await tx.GetSnapshotAsync(docRef, ct);
                if (current.Exists && (current.ContainsField("revision") || current.GetValue<string>("ticker") != clean)) return;
                tx.Set(docRef, new
                {
                    ticker = clean,
                    monthsCount = monthlyCloses.Count,
                    closes = monthlyCloses.ToDictionary(x => x.Key, x => x.Value),
                    updatedAt = FieldValue.ServerTimestamp
                }, SetOptions.MergeAll);
            }, cancellationToken: ct);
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

    // Beside the entries of the administrator, whose documents have the name of a ticker.
    private DocumentReference SharedListPart(FirestoreDb db, string name, int part) => CatalogCollection(db).Document($"_{name}-{part}");

    public async Task<SharedList?> GetSharedListAsync(string name, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var first = await SharedListPart(db, name, 0).GetSnapshotAsync(ct);
        if (!first.Exists) return null;
        var parts = new List<Dictionary<string, object>> { first.ToDictionary() };
        if (parts[0].GetValueOrDefault("parts") is long count and > 1 and < 100)
            parts.AddRange((await db.GetAllSnapshotsAsync(Enumerable.Range(1, (int)count - 1).Select(i => SharedListPart(db, name, i)), ct))
                .Where(d => d.Exists).Select(d => d.ToDictionary()));
        return ParseSharedList(parts);
    }

    public async Task SaveSharedListAsync(string name, SharedList list, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var batch = db.StartBatch();
        foreach (var (payload, i) in SharedListPayloads(list).Select((p, i) => (p, i))) batch.Set(SharedListPart(db, name, i), payload);
        await batch.CommitAsync(ct);
    }

    internal static List<Dictionary<string, object>> SharedListPayloads(SharedList list) =>
        [.. list.Parts.Select((rows, part) => new Dictionary<string, object>
        {
            ["collectedAt"] = list.CollectedAt.UtcDateTime.ToString("O"),
            ["part"] = (long)part,
            ["parts"] = (long)list.Parts.Count,
            ["rows"] = rows
        })];

    /// Null unless every part is there and of the same collection: half a list must not pass for the whole.
    internal static SharedList? ParseSharedList(IReadOnlyList<IReadOnlyDictionary<string, object>> parts)
    {
        if (parts.Count == 0 || parts[0].GetValueOrDefault("collectedAt") is not string at || !DateTimeOffset.TryParse(at,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var collected) || parts[0].GetValueOrDefault("parts") is not long count ||
            count != parts.Count) return null;
        var rows = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].GetValueOrDefault("collectedAt") as string != at || parts[i].GetValueOrDefault("part") is not long part || part != i ||
                parts[i].GetValueOrDefault("rows") is not string text) return null;
            rows.Add(text);
        }
        return new(collected, rows);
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
                ChosenAt: data.TryGetValue("chosenAt", out var ca) ? ca?.ToString() : null,
                CoveredFrom: data.TryGetValue("coveredFrom", out var cf) ? cf?.ToString() : null)
            {
                Sources = ParseSources(data),
                BrapiDividends = data.GetValueOrDefault("brapiDividends") as string,
                Restatement = ParseRestatement(data),
                Divergences = ParseDivergences(data)
            };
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

    public Task SaveCorporateEventHistoryAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events,
        DateOnly? coveredFrom, CancellationToken ct, int? restatement = null) =>
        SaveCorporateEventsAsync(ticker, events, ct, null, coveredFrom, restatement);

    internal static int? ParseRestatement(IReadOnlyDictionary<string, object> data) =>
        data.GetValueOrDefault("restatement") is long version ? (int)version : null;

    public async Task SaveCorporateEventSourcesAsync(string ticker, IReadOnlyDictionary<string, SourceCollection> sources,
        string? brapiDividends, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker) || sources.Count == 0) return;
        try
        {
            var db = factory.GetRequiredDb();
            var clean = ticker.Trim().ToUpperInvariant();
            var docRef = CorporateEventsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
            await db.RunContendedAsync(async tx =>
            {
                var current = await tx.GetSnapshotAsync(docRef, ct);
                tx.Set(docRef, SourcesPayload(clean, sources, brapiDividends, current.Exists), SetOptions.MergeAll);
            }, cancellationToken: ct);
        }
        catch
        {
            // Non-blocking cache write
        }
    }

    // One document, restarted each day. The day that ends goes to days/{yyyy-MM-dd}, in the same transaction.
    private static DocumentReference BrapiUsage(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("usage").Document("brapi");

    public Task<bool> TrySpendBrapiAsync(DateOnly today, bool quote, int daily, int quoteDaily, CancellationToken ct,
        BrapiUse? use = null, BrapiMonth? seen = null, BrapiPending? pending = null) =>
        WriteBrapiAsync(today, daily, pending, seen, ledger => ledger.Spend(quote, daily, quoteDaily, use, DateTimeOffset.UtcNow), ct);

    public Task RecordBrapiAsync(DateOnly today, int daily, BrapiPending pending, BrapiMonth? seen, CancellationToken ct) =>
        WriteBrapiAsync(today, daily, pending, seen, ledger => (true, ledger.Current), ct);

    private async Task<bool> WriteBrapiAsync(DateOnly today, int daily, BrapiPending? pending, BrapiMonth? seen,
        Func<BrapiLedger, (bool Counted, BrapiSpend Next)> change, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var docRef = BrapiUsage(db);
        var (counted, turned) = await db.RunContendedAsync(async tx =>
        {
            var current = await tx.GetSnapshotAsync(docRef, ct);
            var stored = ParseBrapiSpend(current.Exists ? current.ToDictionary() : null);
            var ledger = BrapiLedger.Open(stored, today, daily, pending, seen);
            var (accepted, next) = change(ledger);
            tx.Set(docRef, BrapiSpendPayload(next));
            if (ledger.Ended is { } ended)
                tx.Set(BrapiDay(docRef, ended.Day), BrapiDayPayload(BrapiLedger.Day(ended, DateTimeOffset.UtcNow)));
            return (accepted, ledger.Ended is not null);
        }, cancellationToken: ct);
        if (turned) await CutBrapiDaysAsync(docRef, today.AddDays(-BrapiLedger.DaysKept), ct);
        return counted;
    }

    private static DocumentReference BrapiDay(DocumentReference usage, DateOnly day) => usage.Collection("days").Document(day.ToString("yyyy-MM-dd"));

    // Out of the transaction: the request does not depend on it, and what is left goes in the next turns of the day.
    private static async Task CutBrapiDaysAsync(DocumentReference usage, DateOnly first, CancellationToken ct)
    {
        try
        {
            var old = await usage.Collection("days").WhereLessThan(FieldPath.DocumentId, BrapiDay(usage, first)).Limit(10).GetSnapshotAsync(ct);
            if (old.Count == 0) return;
            var batch = usage.Database.StartBatch();
            foreach (var day in old.Documents) batch.Delete(day.Reference);
            await batch.CommitAsync(ct);
        }
        catch
        {
            // The count is already stored.
        }
    }

    public async Task<IReadOnlyList<BrapiUsageDay>> ListBrapiDaysAsync(DateOnly from, CancellationToken ct)
    {
        var usage = BrapiUsage(factory.GetRequiredDb());
        var days = await usage.Collection("days").WhereGreaterThanOrEqualTo(FieldPath.DocumentId, BrapiDay(usage, from))
            .Limit(BrapiLedger.DaysKept).GetSnapshotAsync(ct);
        return [.. days.Documents.Select(d => ParseBrapiDay(d.Id, d.ToDictionary()))];
    }

    private static Dictionary<string, object> ByUse(BrapiUsageByUse count) => new()
    {
        ["quote"] = count.Quote ?? 0,
        ["history"] = count.History ?? 0,
        ["events"] = count.Events ?? 0,
        ["profile"] = count.Profile ?? 0,
        ["detail"] = count.Detail ?? 0
    };

    private static BrapiUseCount? ParseByUse(object? value)
    {
        if (value is not IReadOnlyDictionary<string, object> map) return null;
        int Of(string use) => (int)Whole(map.GetValueOrDefault(use)).GetValueOrDefault();
        return new(Of("quote"), Of("history"), Of("events"), Of("profile"), Of("detail"));
    }

    private static long? Whole(object? value) => value switch { long l => l, int i => i, _ => null };

    // What is not known is left out.
    internal static Dictionary<string, object> BrapiDayPayload(BrapiUsageDay day)
    {
        var payload = new Dictionary<string, object>();
        if (day.Sent is { } sent) payload["sent"] = ByUse(sent);
        if (day.Refused is { } refused) payload["refused"] = ByUse(refused);
        if (day.Total is { } total) payload["total"] = total;
        if (day.Budget is { } budget) payload["budget"] = budget;
        if (day.PausedMinutes is { } paused) payload["pausedMinutes"] = paused;
        if (day.MonthRemaining is { } remaining) payload["monthRemaining"] = remaining;
        if (day.MonthLimit is { } limit) payload["monthLimit"] = limit;
        return payload;
    }

    internal static BrapiUsageDay ParseBrapiDay(string id, IReadOnlyDictionary<string, object> data) => new(id,
        ParseByUse(data.GetValueOrDefault("sent"))?.View(), ParseByUse(data.GetValueOrDefault("refused"))?.View(),
        (int?)Whole(data.GetValueOrDefault("total")), (int?)Whole(data.GetValueOrDefault("budget")),
        (int?)Whole(data.GetValueOrDefault("pausedMinutes")), Whole(data.GetValueOrDefault("monthRemaining")),
        Whole(data.GetValueOrDefault("monthLimit")));

    public async Task<BrapiSpend?> GetBrapiSpendAsync(CancellationToken ct)
    {
        var current = await BrapiUsage(factory.GetRequiredDb()).GetSnapshotAsync(ct);
        return ParseBrapiSpend(current.Exists ? current.ToDictionary() : null);
    }

    internal static Dictionary<string, object> BrapiSpendPayload(BrapiSpend spend)
    {
        var payload = new Dictionary<string, object>
        {
            ["day"] = spend.Day.ToString("yyyy-MM-dd"),
            ["sent"] = spend.Sent,
            ["quotes"] = spend.Quotes
        };
        if (spend.SentBy is { } sentBy) payload["sentBy"] = ByUse(sentBy.View());
        if (spend.RefusedBy is { } refusedBy) payload["refusedBy"] = ByUse(refusedBy.View());
        if (spend.Budget is { } budget) payload["budget"] = budget;
        if (spend.PausedSeconds is { } paused) payload["pausedSeconds"] = paused;
        if (spend.PausedUntil is { } until) payload["pausedUntil"] = until.UtcDateTime.ToString("O");
        if (spend.Month is not { } month) return payload;
        payload["monthRemaining"] = month.Remaining;
        payload["monthLimit"] = month.Limit;
        payload["monthAt"] = month.At.UtcDateTime.ToString("O");
        if (month.Reset is { } reset) payload["monthReset"] = reset.UtcDateTime.ToString("O");
        return payload;
    }

    internal static BrapiSpend? ParseBrapiSpend(IReadOnlyDictionary<string, object>? data)
    {
        if (data is null || !DateOnly.TryParseExact(data.GetValueOrDefault("day") as string, "yyyy-MM-dd", out var day)) return null;
        DateTimeOffset? Instant(string name) => DateTimeOffset.TryParse(data.GetValueOrDefault(name) as string,
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        long? Number(string name) => Whole(data.GetValueOrDefault(name));
        return new(day, (int)Number("sent").GetValueOrDefault(), (int)Number("quotes").GetValueOrDefault())
        {
            Month = Number("monthRemaining") is { } remaining && Number("monthLimit") is { } limit && Instant("monthAt") is { } at
                ? new(remaining, limit, at, Instant("monthReset")) : null,
            SentBy = ParseByUse(data.GetValueOrDefault("sentBy")),
            RefusedBy = ParseByUse(data.GetValueOrDefault("refusedBy")),
            Budget = (int?)Number("budget"),
            PausedSeconds = (int?)Number("pausedSeconds"),
            PausedUntil = Instant("pausedUntil")
        };
    }

    internal static Dictionary<string, object> SourcesPayload(string clean,
        IReadOnlyDictionary<string, SourceCollection> sources, string? brapiDividends, bool exists)
    {
        // The merge keeps the instants, the events and the date this write does not name.
        var payload = new Dictionary<string, object>
        {
            ["ticker"] = clean,
            ["sources"] = sources.ToDictionary(s => s.Key, object (s) =>
            {
                var instants = new Dictionary<string, object>();
                if (s.Value.AnsweredAt != null) instants["answeredAt"] = s.Value.AnsweredAt;
                if (s.Value.FailedAt != null) instants["failedAt"] = s.Value.FailedAt;
                if (s.Value.Answer != null) instants["answer"] = s.Value.Answer;
                return instants;
            })
        };
        if (brapiDividends != null) payload["brapiDividends"] = brapiDividends;
        if (!exists)
        {
            // Readers treat a document without the list as damaged.
            payload["events"] = new List<object>();
            payload["eventsCount"] = 0;
        }
        return payload;
    }

    internal static IReadOnlyDictionary<string, SourceCollection>? ParseSources(IReadOnlyDictionary<string, object> data) =>
        data.GetValueOrDefault("sources") is IDictionary<string, object> raw
            ? raw.Where(s => s.Value is IDictionary<string, object>).ToDictionary(s => s.Key, s =>
            {
                var instants = (IDictionary<string, object>)s.Value;
                return new SourceCollection(
                    instants.TryGetValue("answeredAt", out var answered) ? answered as string : null,
                    instants.TryGetValue("failedAt", out var failed) ? failed as string : null,
                    instants.TryGetValue("answer", out var answer) ? answer as string : null);
            })
            : null;

    public Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta) => SaveCorporateEventsAsync(ticker, events, ct, meta, null);

    private async Task SaveCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta, DateOnly? coveredFrom, int? restatement = null)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker)) return;
        try
        {
            var db = factory.GetRequiredDb();
            var clean = ticker.Trim().ToUpperInvariant();
            var docRef = CorporateEventsCollection(db).Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
            var serialized = events.Select(EventPayload).ToList();

            var payload = new Dictionary<string, object>
            {
                ["ticker"] = clean,
                ["eventsCount"] = serialized.Count,
                ["events"] = serialized,
                ["updatedAt"] = FieldValue.ServerTimestamp
            };
            // The merge keeps the stored range when this write did not hear from the market feed.
            if (coveredFrom is { } covered) payload["coveredFrom"] = covered.ToString("yyyy-MM-dd");
            if (restatement is { } version) payload["restatement"] = version;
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
            snapshot.UpdateTime.ToString(), CoveredFrom: data.GetValueOrDefault("coveredFrom") as string)
        { Divergences = ParseDivergences(data), Sources = ParseSources(data) };
    }

    private DocumentReference ReviewRef(string ticker, string version) =>
        CorporateEventsCollection(factory.GetRequiredDb()).Document(ticker).Collection("reviews").Document(version);

    // Only the fields needed to recover a previously confirmed window are deserialized.
    private sealed record HistoricalReview(HistoricalWindow Preview, CorporateEventsCacheDocument? Before, string? AppliedAt);
    private sealed record HistoricalWindow(string WindowStart, string WindowEnd, IReadOnlyList<ServerCorporateEvent> ProposedEvents);

    // Operator-only recovery. Never expose an unconditional cache replacement.
    internal Task RestoreDividendWindowAsync(string ticker, string version, CancellationToken ct)
    {
        var db = factory.GetRequiredDb();
        var cache = CorporateEventsCollection(db).Document(ticker);
        var reference = ReviewRef(ticker, version);
        return db.RunContendedAsync(async tx =>
        {
            var stored = await tx.GetSnapshotAsync(reference, ct);
            var current = await tx.GetSnapshotAsync(cache, ct);
            if (!stored.Exists || !current.Exists) throw new DividendReconciliationException("Versão ausente.", 409);
            var review = System.Text.Json.JsonSerializer.Deserialize<HistoricalReview>(stored.GetValue<string>("review"))!;
            var preview = review.Preview;
            bool Inside(ServerCorporateEvent e) => e.Kind.ToLowerInvariant() is "dividend" or "jcp" &&
                string.CompareOrdinal(e.ExDate, preview.WindowStart) >= 0 && string.CompareOrdinal(e.ExDate, preview.WindowEnd) <= 0;
            var events = ParseCorporateEvents(ticker, current.ToDictionary());
            if (review.AppliedAt == null || stored.ContainsField("restoredAt") ||
                !current.TryGetValue<string>("chosenAt", out var applied) || applied != review.AppliedAt ||
                events.Count != current.GetValue<int>("eventsCount") ||
                // The stored review does not have what the document keeps besides the event.
                !events.Where(Inside).Select(e => e with { Aliases = null, Marks = null }).SequenceEqual(preview.ProposedEvents.Where(Inside)))
                throw new DividendReconciliationException("Janela alterada. Restauração recusada.", 409);
            var before = review.Before;
            var restored = events.Where(e => !Inside(e)).Concat((before?.Events ?? []).Where(Inside))
                .OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList();
            tx.Set(cache, DividendPayload(ticker, restored, new(before?.ChosenSource, stored.TryGetValue<string>("previousActor", out var previousActor) ? previousActor : null, before?.ChosenAt)), SetOptions.MergeAll);
            tx.Update(reference, "restoredAt", FieldValue.ServerTimestamp);
        }, cancellationToken: ct);
    }

    public Task PublishOfficialEventsAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, string? revision, CorporateEventsCacheWriteMeta? meta, CancellationToken ct, JobPublication? publication = null) =>
        PublishEventsAsync(factory.GetRequiredDb(), ticker, events, revision, ct, meta, publication);

    public static Task PublishEventsAsync(FirestoreDb db, string ticker, IReadOnlyList<ServerCorporateEvent> events, string? revision, CancellationToken ct, CorporateEventsCacheWriteMeta? meta = null, JobPublication? publication = null)
    {
        var reference = db.Collection("market").Document("shared").Collection("corporateEvents").Document(ticker);
        return db.RunContendedAsync(async tx =>
        {
            var current = await tx.GetSnapshotAsync(reference, ct);
            if ((current.Exists ? current.UpdateTime.ToString() : null) != revision)
                throw new InvalidOperationException("Cache alterado.");
            if (publication != null && !await JobReservations.StageAsync(tx, db, publication, ct)) return;
            tx.Set(reference, DividendPayload(ticker, events, meta), SetOptions.MergeAll);
        }, cancellationToken: ct);
    }

    internal static Dictionary<string, object> EventPayload(ServerCorporateEvent e)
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
        if (e.Aliases != null) d["aliases"] = e.Aliases.ToList<object>();
        if (e.Marks != null) d["marks"] = e.Marks.ToList<object>();
        return d;
    }

    private static TextSet? ParseTexts(object? value) => value is IEnumerable<object> items ? TextSet.Of(items.OfType<string>()) : null;

    /// Only that field of each document leaves the store: the histories are large.
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<DividendDivergence>>> GetDividendDivergencesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        if (tickers.Count == 0) return new Dictionary<string, IReadOnlyList<DividendDivergence>>();
        var db = factory.GetRequiredDb();
        var found = await db.GetAllSnapshotsAsync(tickers.Distinct().Select(CorporateEventsCollection(db).Document), new FieldMask("sources.divergences"), ct);
        return found.Where(d => d.Exists).ToDictionary(d => d.Id, d => ParseDivergences(d.ToDictionary()) ?? [], StringComparer.Ordinal);
    }

    public async Task SaveDividendDivergencesAsync(string ticker, IReadOnlyList<DividendDivergence> divergences, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ticker)) return;
        try
        {
            await CorporateEventsCollection(factory.GetRequiredDb())
                .Document(PortfolioConsolidationEngine.SanitizeDocId(ticker.Trim().ToUpperInvariant()))
                .SetAsync(DivergencesPayload(divergences), SetOptions.MergeAll, ct);
        }
        catch
        {
            // Non-blocking cache write
        }
    }

    /// The list sits next to the state of each source, and the merge keeps those.
    internal static Dictionary<string, object> DivergencesPayload(IReadOnlyList<DividendDivergence> divergences) => new()
    {
        ["sources"] = new Dictionary<string, object>
        {
            ["divergences"] = divergences.Select(object (d) =>
            {
                var row = new Dictionary<string, object> { ["exDate"] = d.ExDate, ["kind"] = d.Kind, ["reason"] = d.Reason };
                if (d.StoredSource != null) row["storedSource"] = d.StoredSource;
                if (d.Stored is { } stored) row["stored"] = stored;
                if (d.Brapi is { } brapi) row["brapi"] = brapi;
                if (d.StoredPayment != null) row["storedPayment"] = d.StoredPayment;
                if (d.BrapiPayment != null) row["brapiPayment"] = d.BrapiPayment;
                return row;
            }).ToList()
        }
    };

    internal static IReadOnlyList<DividendDivergence>? ParseDivergences(IReadOnlyDictionary<string, object> data) =>
        data.GetValueOrDefault("sources") is IDictionary<string, object> sources && sources.TryGetValue("divergences", out var raw) &&
        raw is IEnumerable<object> rows
            ? [.. rows.OfType<Dictionary<string, object>>().Select(m => new DividendDivergence(
                m.GetValueOrDefault("exDate") as string ?? "", m.GetValueOrDefault("kind") as string ?? "", m.GetValueOrDefault("reason") as string ?? "",
                m.GetValueOrDefault("storedSource") as string, TryConvertDouble(m, "stored"), TryConvertDouble(m, "brapi"),
                m.GetValueOrDefault("storedPayment") as string, m.GetValueOrDefault("brapiPayment") as string))]
            : null;

    private static Dictionary<string, object> DividendPayload(string clean, IReadOnlyList<ServerCorporateEvent> events, CorporateEventsCacheWriteMeta? meta)
    {
        var serialized = events.Select(EventPayload).ToList();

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

    internal static List<ServerCorporateEvent> ParseCorporateEvents(string ticker, Dictionary<string, object> data)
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
                Announcement: DateOnly.TryParseExact(m.GetValueOrDefault("announcement")?.ToString(), "yyyy-MM-dd", out var announced) ? announced : null,
                RecordDate: DateOnly.TryParseExact(m.GetValueOrDefault("recordDate")?.ToString(), "yyyy-MM-dd", out var recordDay) ? recordDay : null)
            {
                Aliases = ParseTexts(m.GetValueOrDefault("aliases")),
                Marks = ParseTexts(m.GetValueOrDefault("marks"))
            });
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
