using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Domain.Services;
using System.Globalization;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public static class OfficialSeries
{
    public static string Symbol(string input)
    {
        var ticker = input.Trim().ToUpperInvariant();
        if (ticker.EndsWith(".SA", StringComparison.Ordinal)) ticker = ticker[..^3];
        if (ticker.Length == 0 || !MarketProxyService.IsSafeSymbol(ticker) || MarketProxyService.IsNonExchangeTicker(ticker))
            throw new InvalidDataException("Símbolo inválido.");
        return ticker;
    }

    public static async Task<HashSet<string>> Discover(IPortfolioReader reader, IEnumerable<string> authorized, CancellationToken ct,
        PortfolioReleases? releases = null)
    {
        var ids = authorized.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length is 0 or > 100) throw new InvalidDataException("Escopo inválido.");
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uid in ids)
        {
            if (uid.Contains('/') || string.IsNullOrWhiteSpace(uid)) throw new InvalidDataException();
            var snapshot = (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);
            foreach (var row in snapshot.Transactions)
            {
                if (row.OwnerId != uid) throw new PortfolioConflictException("Titular divergente.");
                if (row.AssetClass is "Renda Fixa" or "Tesouro" or "Previdência / Outros") continue;
                if (!string.IsNullOrWhiteSpace(row.Ticker)) result.Add(Symbol(row.Ticker));
            }
        }
        return result;
    }

    public static async Task<int> Publish(FirestoreDb db, string ticker, string source,
        IReadOnlyDictionary<string, double> points, DateTimeOffset started, CancellationToken ct, JobPublication? publication = null)
    {
        var clean = Symbol(ticker);
        if (points.Count == 0 || points.Any(x => !DateOnly.TryParseExact(x.Key + "-01", "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || !double.IsFinite(x.Value) || x.Value <= 0))
            throw new InvalidDataException("Partição inválida.");
        var reference = db.Collection("market").Document("shared").Collection("monthlyCloses")
            .Document(PortfolioConsolidationEngine.SanitizeDocId(clean));
        return await db.RunTransactionAsync(async tx =>
        {
            var doc = await tx.GetSnapshotAsync(reference, ct);
            if (doc.Exists && (doc.GetValue<string>("ticker") != clean ||
                doc.UpdateTime!.Value.ToDateTimeOffset() > started))
                throw new InvalidDataException("Colisão ou versão concorrente.");
            var closes = doc.Exists ? doc.GetValue<Dictionary<string, double>>("closes") : new();
            var origins = doc.Exists && doc.TryGetValue<Dictionary<string, string>>("origins", out var map)
                ? map : new Dictionary<string, string>();
            var previous = new Dictionary<string, object>();
            var changes = new Dictionary<string, double>();
            foreach (var (month, value) in points)
            {
                var origin = origins.GetValueOrDefault(month, "legacy");
                if (closes.TryGetValue(month, out var old))
                {
                    if (origin != "legacy" && origin != source) throw new InvalidDataException("Bases distintas.");
                    if (old == value && origin == source) continue;
                    previous[month] = new { value = old, source = origin };
                }
                closes[month] = changes[month] = value;
                origins[month] = source;
            }
            if (publication != null && !await JobReservations.StageAsync(tx, db, publication, ct))
                return publication.Lease.Rehearsal ? changes.Count : 0;
            if (changes.Count == 0) return 0;
            var revision = reference.Collection("seriesRevisions").Document();
            tx.Create(revision, new { source, previous, changes, collectedAt = FieldValue.ServerTimestamp });
            tx.Set(reference, new
            {
                ticker = clean,
                closes,
                origins,
                revision = revision.Id,
                through = closes.Keys.Order().Last(),
                monthsCount = closes.Count,
                updatedAt = FieldValue.ServerTimestamp
            },
                SetOptions.MergeAll);
            return changes.Count;
        }, cancellationToken: ct);
    }
}
