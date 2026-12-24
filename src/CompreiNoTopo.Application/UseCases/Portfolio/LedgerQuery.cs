using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;


public sealed record LedgerFilter(string View = "transactions", string? From = null, string? To = null,
    string? Status = null, string? AssetClass = null, string? Source = null, string? Instrument = null,
    string? Q = null, int Size = 50)
{
    public bool Valid => View is "transactions" or "income" or "rights" && Size is >= 1 and <= 200 &&
        new[] { From, To }.All(s => s == null || DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) && day.Year is >= 1900 and <= 2200) &&
        (From == null || To == null || string.CompareOrdinal(From, To) <= 0) &&
        new[] { Status, AssetClass, Source, Instrument, Q }.All(s => s == null || s.Length <= 128);
}

public sealed record LedgerRow(string Id, string Date, string Instrument, string AssetClass, string Type,
    string Source, string Status, decimal? AmountBrl);
public sealed record LedgerMonth(string Month, int Count, decimal? AmountBrl);
public sealed record LedgerPage(long Revision, string QueryId, string Currency, string? CoverageStart, bool Complete,
    int KnownCount, int? TotalCount, int? Omitted, decimal KnownAmountBrl, int Unpriced,
    LedgerMonth[] Months, LedgerRow[] Rows, string? NextCursor);
public sealed class LedgerRestartException : Exception;

public static class LedgerQuery
{
    public static async Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data,
        ISharedMarketRepository market, ITreasuryPriceProvider treasury, CancellationToken ct)
    {
        var tickers = data.Transactions.Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
            PortfolioConstants.NormalizeAssetClass(t.AssetClass) is not ("Renda Fixa" or "Tesouro" or "Previdência / Outros"))
            .Select(t => t.Ticker!.Trim().ToUpperInvariant()).Distinct();
        var events = new System.Collections.Concurrent.ConcurrentDictionary<string, List<HistoricalDividendEvent>>();
        var missing = 0;
        await Parallel.ForEachAsync(tickers, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (ticker, token) =>
            {
                if (ticker.Contains('/')) { Interlocked.Increment(ref missing); return; }
                CorporateEventsCacheDocument? cached;
                try { cached = await market.ReadDividendBaseAsync(ticker, token); }
                catch (DividendReconciliationException) { Interlocked.Increment(ref missing); return; }
                if (cached == null)
                {
                    Interlocked.Increment(ref missing);
                    var partial = new List<HistoricalDividendEvent>();
                    if (DividendArchive.Supplement(ticker, partial)) events[ticker] = partial;
                    return;
                }
                var list = new List<HistoricalDividendEvent>();
                foreach (var ev in cached.Events)
                {
                    var kind = ev.Kind.ToLowerInvariant();
                    if (kind is not ("dividend" or "jcp")) continue;
                    DateOnly? payment = DateOnly.TryParseExact(ev.PaymentDate, "yyyy-MM-dd", out var date) ? date : null;
                    if (ev.AmountPerShare is not > 0 || payment == null && !string.IsNullOrEmpty(ev.PaymentDate))
                    { Interlocked.Increment(ref missing); continue; }
                    list.Add(new(DateOnly.ParseExact(ev.ExDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ev.AmountPerShare.Value, ev.Currency, kind == "jcp", payment, ev.Source, ev.Label,
                        ev.PublicEventId ?? ev.Id, ev.Installment, ev.Revision, ev.Announcement, ev.RecordDate));
                }
                if (DividendArchive.Supplement(ticker, list)) Interlocked.Increment(ref missing);
                events[ticker] = CorporateDividendCanonicalizer.Canonicalize(list, ticker: ticker);
            });
        var fx = events.Values.SelectMany(v => v).Any(v => v.Currency == "USD")
            ? await treasury.GetHistoricalMonthlyPtaxUsdBrlAsync(ct) : null;
        return new(CorporateDividendsByTicker: events, MonthlyUsdBrl: fx, IncomeOverrides: data.CorporateEventOverrides,
            IncomeUnavailable: missing > 0);
    }

    public static LedgerPage Build(PortfolioSnapshot data, string uid, DateOnly today, LedgerFilter filter,
        ConsolidationMarketContext? market = null, string? cursor = null, string? exportQuery = null)
    {
        data.RequireComplete(uid).RequireCurrent();
        if (!filter.Valid || data.Transactions.Any(t => t.OwnerId != uid) || data.Assets.Any(a => a.OwnerId != uid)
            || data.CorporateEventOverrides.Any(o => o.OwnerId != uid)) throw new PortfolioConflictException("Carteira inconsistente.");
        if (data.Transactions.Any(t => !DateOnly.TryParseExact(t.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            throw new PortfolioConflictException("Data de lançamento inconsistente.");
        var start = data.Transactions.Select(t => t.Date).Min(StringComparer.Ordinal);
        bool complete = true;
        IEnumerable<LedgerRow> source;
        if (filter.View == "transactions")
            source = data.Transactions.Select(t => new LedgerRow(t.Id, t.Date, t.Ticker ?? t.CustomProductId ?? "",
                t.AssetClass, t.Type, "manual", t.Status, (decimal)t.TotalBrl));
        else
        {
            var summary = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(data.Transactions,
                data.Assets, today, market, int.MaxValue);
            var book = summary.IncomeBook!;
            complete = book.Complete;
            var classes = summary.Entries.GroupBy(r => r.Ticker).ToDictionary(g => g.Key, g => g.First().AssetClass);
            foreach (var tx in data.Transactions.Where(t => t.Ticker != null))
                classes.TryAdd(tx.Ticker!.Trim().ToUpperInvariant(), PortfolioConstants.NormalizeAssetClass(tx.AssetClass));
            source = filter.View == "income"
                ? summary.Entries.Select(r => new LedgerRow(r.Id, r.Date, r.Ticker, r.AssetClass, r.Type, r.Source, r.Status, (decimal)r.NetTotalBrl))
                : book.Rights.Select(r => new LedgerRow(JsonSerializer.Serialize(new[] { r.Ticker, r.EventId, r.Installment }),
                    r.RecordDate, r.Ticker, classes.GetValueOrDefault(r.Ticker, ""), r.Type, r.Source, r.Status, (decimal?)r.NetBrl));
        }
        static bool Is(string actual, string? expected) => expected == null || actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        var rows = source.Where(r => (filter.From == null || string.CompareOrdinal(r.Date, filter.From) >= 0)
            && (filter.To == null || string.CompareOrdinal(r.Date, filter.To) <= 0) && Is(r.Status, filter.Status)
            && Is(r.AssetClass, filter.AssetClass) && Is(r.Source, filter.Source) && Is(r.Instrument, filter.Instrument)
            && (filter.Q == null || new[] { r.Id, r.Instrument, r.Type, r.Source, r.Status, r.AssetClass }
                .Any(v => v.Contains(filter.Q, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(r => r.Date, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ThenBy(r => r.Instrument, StringComparer.Ordinal).ToArray();
        var revision = data.Coverage!.Revision;
        static string Tag(object value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(value)));
        var id = Tag(new { uid, revision, data.Coverage.ReadToken, filter, today, complete, start, rows });
        string Token(int index) => index + "." + Tag(new { id, index });
        var offset = 0;
        if (cursor != null && (!int.TryParse(cursor.Split('.')[0], out offset) || offset <= 0 ||
            offset >= rows.Length || cursor != Token(offset) || exportQuery != null)) throw new LedgerRestartException();
        if (exportQuery != null && (exportQuery != id || !complete)) throw new LedgerRestartException();
        var page = exportQuery == null ? rows.Skip(offset).Take(filter.Size).ToArray() : rows;
        var groups = rows.GroupBy(r => r.Date[..7]).ToDictionary(g => g.Key);
        var months = new List<LedgerMonth>();
        var first = filter.From ?? start;
        var last = filter.To ?? (rows.Length > 0 && string.CompareOrdinal(rows[0].Date, today.ToString("yyyy-MM-dd")) > 0
            ? rows[0].Date : today.ToString("yyyy-MM-dd"));
        if (first != null && DateOnly.TryParseExact(first, "yyyy-MM-dd", out var begin))
        {
            for (var day = new DateOnly(begin.Year, begin.Month, 1); string.CompareOrdinal(day.ToString("yyyy-MM-dd"), last) <= 0; day = day.AddMonths(1))
            {
                var key = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                var group = groups.GetValueOrDefault(key);
                months.Add(new(key, group?.Count() ?? 0, complete && start != null && string.CompareOrdinal(key, start[..7]) >= 0 &&
                    group?.Any(r => r.AmountBrl == null) != true ? group?.Sum(r => r.AmountBrl) ?? 0m : null));
                if (day.Year == 9999 && day.Month == 12) break;
            }
        }
        return new(revision, id, "BRL", start, complete, rows.Length, complete ? rows.Length : null, complete ? rows.Length - page.Length : null,
            rows.Sum(r => r.AmountBrl ?? 0), rows.Count(r => r.AmountBrl == null), months.ToArray(), page,
            offset + page.Length < rows.Length ? Token(offset + page.Length) : null);
    }
}
