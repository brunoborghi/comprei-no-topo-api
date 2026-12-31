using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

/// Updated counts the tickers stored in this run, and Gaps the ones that did not answer.
public sealed record DailyClosesStep(int Tickers, int Updated, int Gaps, IReadOnlyList<string> Issues);

// The closes of each day of what is held in B3, as traded and adjusted, in the shared store.
public sealed partial class MarketProxyService
{
    /// Ten years of twenty tickers do not fit in the time of one request.
    private const int WholeSeriesBatch = 5;
    /// Days already stored that are asked again: a payment or a split changes the adjusted close of the days before it.
    private const int DailyOverlapDays = 10;
    /// Behind this a ticker has probably left the exchange. All of them are asked together.
    private const int DailyBehindDays = 30;
    private const string DailySource = "brapi";
    private static readonly TimeSpan DailyStepLimit = TimeSpan.FromSeconds(90), TradedAge = TimeSpan.FromHours(1);

    private bool TradedInUse => _sharedMarketRepository is { IsConfigured: true } && Sources.BrapiFirst(MarketData.Candles);

    private Task<TradingSessions> CalendarAsync(CancellationToken ct) =>
        _calendar?.ReadAsync(TradingSessions.DayOf(_clock.GetUtcNow()), ct) ?? Task.FromResult(TradingSessions.Fallback);

    private static string TradedKey(string ticker) => "traded:" + ticker;

    public async Task<TradedCloses?> GetTradedClosesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        if (!TradedInUse) return null;
        var calendar = CalendarAsync(ct);
        var raw = new Dictionary<string, IReadOnlyDictionary<DateOnly, double>>(StringComparer.Ordinal);
        var due = new List<string>();
        foreach (var ticker in tickers.Where(IsBrazilianExchangeTicker).Distinct(StringComparer.Ordinal))
            if (_cache.TryGetValue(TradedKey(ticker), out IReadOnlyDictionary<DateOnly, double>? kept) && kept is not null) raw[ticker] = kept;
            else due.Add(ticker);
        if (due.Count > 0)
        {
            var stored = await _sharedMarketRepository!.GetDailyClosesAsync(due, ct);
            // Absent is remembered too: until the first collection the store is not read on every change of the ledger.
            foreach (var ticker in due)
                raw[ticker] = _cache.Store(TradedKey(ticker), stored.GetValueOrDefault(ticker) is { Source: DailySource } found
                    ? found.Closes : new Dictionary<DateOnly, double>(), TradedAge);
        }
        return new(raw.Where(r => r.Value.Count > 0).ToDictionary(StringComparer.Ordinal), await calendar);
    }

    /// The sessions that ended since the last run and, for a new ticker or one whose past changed, ten years.
    /// Null when brapi is not the first source. A failure is told and never thrown.
    public async Task<DailyClosesStep?> CollectDailyClosesAsync(IReadOnlyList<string> tickers, CancellationToken ct)
    {
        if (!TradedInUse || !_brapi.Configured) return null;
        string[] covered = [.. tickers.Select(BrapiSymbols.Canonical).Where(IsBrazilianExchangeTicker).Distinct(StringComparer.Ordinal)];
        if (covered.Length == 0) return new(0, 0, 0, []);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DailyStepLimit);
        var (updated, waiting) = (0, covered.ToHashSet(StringComparer.Ordinal));
        try
        {
            var today = TradingSessions.DayOf(_clock.GetUtcNow());
            // The session of today may still change: it enters tomorrow.
            var last = (await CalendarAsync(limit.Token)).Before(today).Date;
            var stored = (await _sharedMarketRepository!.GetDailyClosesAsync(covered, limit.Token))
                .Where(s => s.Value is { Source: DailySource, Closes.Count: > 0 }).ToDictionary(StringComparer.Ordinal);
            waiting.RemoveWhere(t => stored.TryGetValue(t, out var kept) && kept.Closes.Keys.Max() >= last);

            var whole = waiting.Where(t => !stored.ContainsKey(t)).ToList();
            foreach (var group in waiting.Where(stored.ContainsKey).Select(t => (Ticker: t, Last: stored[t].Closes.Keys.Max()))
                .GroupBy(t => t.Last < last.AddDays(-DailyBehindDays) ? DateOnly.MinValue : t.Last).ToList())
            {
                var from = group.Min(t => t.Last).AddDays(-DailyOverlapDays);
                var answer = await _brapi.HistoryAsync(group.Select(t => t.Ticker), from, today, "1d", true, limit.Token);
                var documents = new List<DailyCloses>();
                foreach (var (ticker, rows) in RowsOf(answer).Where(r => stored.ContainsKey(r.Key)))
                {
                    var (raw, adjusted) = DailyOf(rows, last);
                    if (Joined(stored[ticker], raw, adjusted) is not { } joined) { whole.Add(ticker); continue; }
                    waiting.Remove(ticker);
                    if (joined.Closes.Count != stored[ticker].Closes.Count) documents.Add(joined);
                }
                await KeepAsync(documents);
            }

            await Parallel.ForEachAsync(whole.Chunk(WholeSeriesBatch), new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = limit.Token },
                async (batch, token) =>
                {
                    var documents = new List<DailyCloses>();
                    foreach (var (ticker, rows) in RowsOf(await _brapi.HistoryAsync(batch, "10y", "1d", true, token)))
                    {
                        var (raw, adjusted) = DailyOf(rows, last);
                        if (raw.Count == 0) continue;
                        // What was traded does not change: a day older than the answer stays. Its adjusted close is of another scale.
                        if (stored.TryGetValue(ticker, out var kept))
                            foreach (var (day, close) in kept.Closes)
                                if (day < raw.Keys.First()) raw[day] = close;
                        documents.Add(new(ticker, "BRL", DailySource, raw) { Adjusted = adjusted });
                    }
                    await KeepAsync(documents);
                    lock (waiting) foreach (var document in documents) waiting.Remove(document.Symbol);
                });

            async Task KeepAsync(List<DailyCloses> documents)
            {
                if (documents.Count == 0) return;
                await _sharedMarketRepository!.SaveDailyClosesAsync(documents, limit.Token);
                Interlocked.Add(ref updated, documents.Count);
                foreach (var document in documents)
                {
                    _cache.Remove(TradedKey(document.Symbol));
                    // The official series may not exist yet. The next session tries again, as after a failure.
                    try { await _sharedMarketRepository.SaveBrapiMonthlyClosesAsync(document.Symbol, MonthlyOf(document.Closes, today), limit.Token); }
                    catch (Exception) when (!limit.IsCancellationRequested) { }
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // What was already stored stays, and the rest is counted below.
        }
        return new(covered.Length, updated, waiting.Count, waiting.Count > 0 ? ["brapi_daily_closes_unavailable"] : []);
    }

    /// The traded close is never replaced by the adjusted one: a day without it is a day without a price.
    private static (SortedDictionary<DateOnly, double> Raw, Dictionary<DateOnly, double> Adjusted) DailyOf(BrapiSeries series, DateOnly last)
    {
        static bool Valid(double? price) => price is > 0 and var value && double.IsFinite(value);
        var (raw, adjusted) = (new SortedDictionary<DateOnly, double>(), new Dictionary<DateOnly, double>());
        foreach (var bar in series.HistoricalDataPrice ?? [])
        {
            if (bar.Date is <= 0 or >= 253402300800 || !Valid(bar.RawClose)) continue;
            var day = TradingSessions.DayOf(DateTimeOffset.FromUnixTimeSeconds(bar.Date));
            if (day > last) continue;
            raw[day] = Math.Round(bar.RawClose!.Value, 4);
            if (Valid(bar.AdjustedClose)) adjusted[day] = Math.Round(bar.AdjustedClose!.Value, 4);
        }
        return (raw, adjusted);
    }

    /// Null when the past is not the one stored: nothing in common, or an adjusted close that a payment or a split changed.
    private static DailyCloses? Joined(DailyCloses stored, IReadOnlyDictionary<DateOnly, double> raw, IReadOnlyDictionary<DateOnly, double> adjusted)
    {
        static bool Same(double a, double b) => Math.Abs(a - b) <= Math.Max(0.0002, 0.0001 * b);
        var before = stored.Adjusted ?? new Dictionary<DateOnly, double>();
        var common = raw.Keys.Where(stored.Closes.ContainsKey).ToList();
        if (common.Count == 0 || common.Any(d => !Same(raw[d], stored.Closes[d]) ||
            before.TryGetValue(d, out var old) != adjusted.TryGetValue(d, out var now) || !Same(old, now))) return null;
        return stored with
        {
            Closes = stored.Closes.Concat(raw.Where(r => !stored.Closes.ContainsKey(r.Key))).ToDictionary(),
            Adjusted = before.Concat(adjusted.Where(a => !before.ContainsKey(a.Key))).ToDictionary()
        };
    }

    /// The last close of each month that is over.
    private static Dictionary<string, double> MonthlyOf(IReadOnlyDictionary<DateOnly, double> closes, DateOnly today) =>
        closes.Where(c => (c.Key.Year, c.Key.Month) != (today.Year, today.Month)).GroupBy(c => c.Key.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture))
            .ToDictionary(g => g.Key, g => g.MaxBy(c => c.Key).Value, StringComparer.Ordinal);
}
