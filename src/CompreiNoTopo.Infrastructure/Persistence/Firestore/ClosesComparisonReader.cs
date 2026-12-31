using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// One read of each document that has closes of brapi, only when the administrator asks.
public sealed class ClosesComparisonReader(FirestoreDbFactory factory) : IClosesComparisonReader
{
    internal const string Field = "brapiClose", Since = "brapiCloseSince", Official = "b3.raw";
    public const double ThresholdPct = 0.5;
    // More than the tickers one collection takes.
    private const int Limit = 300;

    public async Task<SourceReading<ClosesComparison>> ReadAsync(CancellationToken ct)
    {
        if (!factory.IsConfigured) return new(ReadingReasons.NotAvailable);
        // A document without the field is not in the order, and so is not read.
        var found = await factory.GetRequiredDb().Collection("market").Document("shared").Collection("monthlyCloses")
            .OrderBy(Since).Limit(Limit).Select("ticker", "closes", "origins", Field, Since).GetSnapshotAsync(ct);
        var rows = found.Documents.Select(d => Compare(d.GetValue<string>("ticker"),
            d.GetValue<Timestamp>(Since).ToDateTimeOffset(), Map<double>(d, "closes"), Map<string>(d, "origins"), Map<double>(d, Field)))
            .OrderBy(r => r.Ticker, StringComparer.Ordinal).ToList();
        return rows.Count == 0 ? new SourceReading<ClosesComparison>(ReadingReasons.NotAvailable) : new ClosesComparison(ThresholdPct, rows);
    }

    private static Dictionary<string, T> Map<T>(DocumentSnapshot document, string field) =>
        document.TryGetValue<Dictionary<string, T>>(field, out var map) ? map : [];

    /// Only the months of the official file count: another origin is not what brapi would replace.
    internal static ComparedCloses Compare(string ticker, DateTimeOffset since, IReadOnlyDictionary<string, double> closes,
        IReadOnlyDictionary<string, string> origins, IReadOnlyDictionary<string, double> brapi)
    {
        var months = brapi.Keys.Where(m => origins.GetValueOrDefault(m) == Official && closes.GetValueOrDefault(m) > 0)
            .Order(StringComparer.Ordinal).ToList();
        var differences = months.Select(m => (Month: m, Pct: (brapi[m] / closes[m] - 1) * 100)).Where(d => Math.Abs(d.Pct) > ThresholdPct)
            .Select(d => new CloseDifference(d.Month, closes[d.Month], brapi[d.Month], Math.Round(d.Pct, 2))).ToList();
        return new(ticker, since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), months.Count, months.FirstOrDefault(), months.LastOrDefault(), differences);
    }
}
