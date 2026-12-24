using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record Disclosure(string Ticker, DateOnly Record, DateOnly Pay, double Rate, bool Jcp, string Source, string Id, int Revision, string Hash = "");

public static class DividendArchive
{
    public static string? Version { get; } = Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_SHA256") is { Length: > 0 } value ? value : null;

    public static ConsolidationMarketContext ForMutation(IEnumerable<CompreiNoTopo.Domain.Entities.PortfolioTransaction> transactions, ConsolidationMarketContext context)
    {
        context = TwrPrivateRelease.Attach(transactions, ReturnPriceRelease.Attach(context));
        if (Version == null) return context;
        var map = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ticker in transactions.Select(x => x.Ticker).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var list = new List<HistoricalDividendEvent>();
            if (Supplement(ticker, list)) map[ticker] = list;
        }
        return map.Count == 0 ? context : context with { CorporateDividendsByTicker = map, IncomeUnavailable = true };
    }

    public static bool Applies(string ticker) => Release.Value?.Contains(ticker) == true;

    // Immutable release selected at process startup. An absent release preserves legacy reads.
    private static readonly Lazy<ILookup<string, Disclosure>?> Release = new(() =>
    {
        var hash = Version;
        if (string.IsNullOrEmpty(hash)) return null;
        return Load(Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_DIR") ?? AppContext.BaseDirectory, hash)
            .ToLookup(x => x.Ticker, StringComparer.OrdinalIgnoreCase);
    });

    public static Disclosure[] Load(string directory, string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid release");
        var bytes = File.ReadAllBytes(Path.Combine(directory, hash + ".json"));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Dividend release hash mismatch");
        var rows = JsonSerializer.Deserialize<Disclosure[]>(bytes) ?? throw new InvalidDataException();
        if (rows.Length == 0 || rows.Any(x => x.Record == default || x.Pay < x.Record || !(x.Rate > 0) ||
            x.Revision < 1 || string.IsNullOrWhiteSpace(x.Ticker) || string.IsNullOrWhiteSpace(x.Id) ||
            x.Hash is not {Length: 64} || !x.Hash.All(Uri.IsHexDigit) ||
            x.Source is not ("ri" or "cvm-ipe" or "fundosnet" or "ri-bancos")) ||
            rows.DistinctBy(x => x.Id).Count() != rows.Length ||
            rows.DistinctBy(x => (x.Ticker,x.Record,x.Pay,x.Jcp)).Count() != rows.Length)
            throw new InvalidDataException("Invalid or duplicate distribution");
        return rows;
    }

    public static bool Supplement(string ticker, List<HistoricalDividendEvent> events)
    {
        var archive = Release.Value;
        if (archive == null || !archive.Contains(ticker)) return false;
        var rows = archive[ticker].ToList();
        foreach (var row in rows) Reconcile(events, row, rows);
        return true; // Evidence of events alone never certifies interval completeness.
    }

    public static string Reconcile(List<HistoricalDividendEvent> events, Disclosure item, IReadOnlyList<Disclosure> rows)
    {
        if (events.Any(e => e.RecordDate == null && e.IsJcp == item.Jcp &&
            (e.PaymentDate == item.Pay || e.ExDate == item.Record))) return "unresolved";
        if (events.Any(e => e.RecordDate == item.Record && e.IsJcp == item.Jcp && e.PaymentDate == null) &&
            rows.Count(x => x.Ticker == item.Ticker && x.Jcp == item.Jcp &&
                x.Record == item.Record && x.Rate == item.Rate) > 1) return "ambiguous";
        return MergeDisclosure(events, item);
    }

    public static string MergeDisclosure(List<HistoricalDividendEvent> events, Disclosure item)
    {
        var group = events.Where(e => e.RecordDate == item.Record && e.IsJcp == item.Jcp).ToList();
        var dated = group.Where(e => e.PaymentDate == item.Pay).ToList();
        // RI publishes six decimal places. Never replace the more precise B3 amount.
        bool Compatible(HistoricalDividendEvent e) => item.Source == "ri"
            ? Math.Round((decimal)e.AmountPerShare, 6, MidpointRounding.AwayFromZero) == (decimal)item.Rate
            : (decimal)e.AmountPerShare == (decimal)item.Rate;
        if (dated.Count > 0)
            return dated.Count == 1 && Compatible(dated[0]) ? "confirmed" : "conflict";

        var missing = group.Where(e => e.PaymentDate == null).ToList();
        if (missing.Count > 0)
        {
            var matches = missing.Where(Compatible).ToList();
            if (matches.Count != 1) return "unresolved";
            events.Remove(matches[0]);
            events.Add(matches[0] with { PaymentDate = item.Pay, Source = item.Source, EventId = item.Id, Revision = item.Revision });
            return "completed";
        }
        events.Add(new HistoricalDividendEvent(item.Record, item.Rate, "BRL", item.Jcp, item.Pay,
            item.Source, item.Jcp ? "JCP" : item.Source == "fundosnet" ? "RENDIMENTO" : "DIVIDENDO",
            item.Id, Revision: item.Revision, RecordDate: item.Record));
        return "added";
    }

}
