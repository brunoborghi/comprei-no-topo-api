using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using MarketReading = CompreiNoTopo.Application.UseCases.Market.MarketReading;

namespace CompreiNoTopo.Infrastructure.Jobs;

/// The differences each collection recorded between brapi and the scraped pages.
public sealed class FundamentalsComparisonReader(FirestoreDbFactory factory) : IFundamentalsComparisonReader
{
    public async Task<SourceReading<FundamentalsComparison>> ReadAsync(CancellationToken ct)
    {
        if (!factory.IsConfigured) return new(ReadingReasons.NotAvailable);
        var (pairs, issuers) = await ComparisonDays.Read(factory.GetRequiredDb(), ct);
        return ComparisonDays.Report(pairs, issuers) is { } report
            ? report : new SourceReading<FundamentalsComparison>(ReadingReasons.NotAvailable);
    }
}

/// One indicator of one ticker in one scraped page, against brapi, on the day the page was read.
internal sealed record ComparedPair(string Indicator, string Source, string Ticker, DateOnly Day, double DiffPct);

/// Where the CNPJ of one share in a portfolio came from, and whether brapi and a page name different companies.
internal sealed record IssuerSource(string Ticker, string Origin, bool Differs);

/// One document for each day, under marketFundamentals/_compare. A page is read once a day, and a second
/// reading on the same day takes the place of the first.
internal static class ComparisonDays
{
    private const int Days = 45;

    // The price moves the multiples: only what was read in the same run says something about the source.
    private static readonly TimeSpan SameRun = TimeSpan.FromHours(1);

    private static readonly (string Key, Func<FundamentusRow, double?> Get, bool ZeroIsAbsent)[] Indicators =
    [
        ("pl", x => x.Pl, true), ("pvp", x => x.Pvp, true), ("roePct", x => x.RoePct, true), ("dividendYieldPct", x => x.DividendYieldPct, false),
        ("evEbitda", x => x.EvEbitda, true), ("roicPct", x => x.RoicPct, true), ("lpa", x => x.Lpa, true), ("vpa", x => x.Vpa, true),
        ("vacancyPct", x => x.VacancyPct, false)
    ];

    private static CollectionReference Collection(FirestoreDb db) => db.Collection("marketFundamentals/_compare/days");
    private static string Id(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static IEnumerable<ComparedPair> Pairs(string ticker, MarketReading brapi, MarketReading page)
    {
        if ((brapi.CollectedAt - page.CollectedAt).Duration() > SameRun) yield break;
        foreach (var (key, get, zeroIsAbsent) in Indicators)
            if (get(brapi.Values) is double ours && get(page.Values) is double theirs && !(zeroIsAbsent && theirs == 0) &&
                !OfficialIndicators.Restricted(ticker, key))
                yield return new(key, page.Source, ticker, DateOnly.FromDateTime(page.CollectedAt.UtcDateTime),
                    Math.Round(IndicatorDifference.Percent(ours, theirs), 2));
    }

    /// Null when nothing was compared.
    public static FundamentalsComparison? Report(IEnumerable<ComparedPair> pairs, IReadOnlyCollection<IssuerSource>? issuers = null)
    {
        var known = pairs.ToLookup(p => p.Indicator);
        var rows = Indicators.Where(i => known.Contains(i.Key)).Select(i =>
        {
            var all = known[i.Key].ToArray();
            return new IndicatorComparison(i.Key, all.Length, Median(all),
                [.. all.GroupBy(p => p.Ticker).Select(g => (g.Key, Diff: Median(g))).Where(t => t.Diff > IndicatorDifference.LimitPct)
                    .OrderByDescending(t => t.Diff).ThenBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key)],
                Id(all.Min(p => p.Day)), Id(all.Max(p => p.Day)));
        }).ToArray();
        if (rows.Length == 0 && issuers is not { Count: > 0 }) return null;
        return new(rows) { Identity = issuers is { Count: > 0 } ? Origins(issuers) : null };
    }

    private static IssuerOrigins Origins(IReadOnlyCollection<IssuerSource> issuers)
    {
        int Of(string origin) => issuers.Count(i => i.Origin == origin);
        return new(Of(IssuerIdentity.Pinned), Of(IssuerIdentity.Official), Of(IssuerIdentity.Provider), Of(IssuerIdentity.Page), Of(IssuerIdentity.Missing),
            [.. issuers.Where(i => i.Differs).Select(i => i.Ticker).Order(StringComparer.Ordinal)]);
    }

    private static double Median(IEnumerable<ComparedPair> pairs)
    {
        var sorted = pairs.Select(p => p.DiffPct).Order().ToArray();
        return Math.Round((sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2, 2);
    }

    /// The issuers are of today. A later run of the day takes the place of each ticker it has.
    public static async Task Save(FirestoreDb db, IReadOnlyCollection<ComparedPair> pairs, IReadOnlyCollection<IssuerSource> issuers,
        JobLease lease, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var byDay = pairs.ToLookup(p => p.Day);
        foreach (var date in pairs.Select(p => p.Day).Concat(issuers.Count > 0 ? [today] : []).Distinct())
        {
            var day = byDay[date];
            var saved = await Collection(db).Document(Id(date)).GetSnapshotAsync(ct);
            var kept = Stored(saved).ToDictionary(p => (p.Indicator, p.Source, p.Ticker));
            foreach (var pair in day) kept[(pair.Indicator, pair.Source, pair.Ticker)] = pair;
            var json = kept.Values.GroupBy(p => p.Indicator).ToDictionary(i => i.Key, i => i.GroupBy(p => p.Source)
                .ToDictionary(s => s.Key, s => s.ToDictionary(p => p.Ticker, p => p.DiffPct)));
            var values = new Dictionary<string, object>
            {
                ["json"] = JsonSerializer.Serialize(json),
                ["count"] = kept.Count,
                ["updatedAt"] = DateTime.UtcNow
            };
            if (date == today && issuers.Count > 0)
            {
                var known = Issuers(saved).ToDictionary(i => i.Ticker);
                foreach (var issuer in issuers) known[issuer.Ticker] = issuer;
                values["issuers"] = JsonSerializer.Serialize(known.Values);
            }
            await JobDocuments.SaveAsync(saved, values, lease.Step("compare/" + saved.Id), ct);
        }
    }

    public static async Task<(IReadOnlyList<ComparedPair> Pairs, IReadOnlyList<IssuerSource> Issuers)> Read(FirestoreDb db, CancellationToken ct)
    {
        var since = Id(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-Days));
        var days = await Collection(db).WhereGreaterThanOrEqualTo(FieldPath.DocumentId, since).Limit(Days + 1).GetSnapshotAsync(ct);
        return ([.. days.Documents.SelectMany(Stored)],
            days.Documents.OrderByDescending(d => d.Id, StringComparer.Ordinal).Select(Issuers).FirstOrDefault(i => i.Length > 0) ?? []);
    }

    private static IssuerSource[] Issuers(DocumentSnapshot saved) =>
        saved.Exists && saved.TryGetValue<string>("issuers", out var json) ? JsonSerializer.Deserialize<IssuerSource[]>(json) ?? [] : [];

    private static IEnumerable<ComparedPair> Stored(DocumentSnapshot saved)
    {
        if (!saved.Exists || !saved.TryGetValue<string>("json", out var json) ||
            !DateOnly.TryParseExact(saved.Id, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return [];
        return from indicator in JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, double>>>>(json) ?? []
               from source in indicator.Value
               where FundamentalsWorker.ScrapedPages.Contains(source.Key)
               from ticker in source.Value
               select new ComparedPair(indicator.Key, source.Key, ticker.Key, day, ticker.Value);
    }
}
