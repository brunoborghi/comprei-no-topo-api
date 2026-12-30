using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

// Prices and candles of B3 when brapi is the first source.
public sealed partial class MarketProxyService
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private static readonly TimeSpan SessionStart = TimeSpan.FromHours(10), SessionEnd = TimeSpan.FromHours(18);
    private static readonly TimeSpan BrapiOpenAge = TimeSpan.FromSeconds(120), BrapiClosedAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OperationalAge = TimeSpan.FromMinutes(30);

    /// The provider has only the close of the day for these, and their bare codes are other assets abroad.
    private static readonly HashSet<string> CloseOnlyIndexes = new(StringComparer.Ordinal) { "IFIX", "IDIV", "SMLL" };

    /// What the provider answered and when. A null value is an answer without the symbol, or a failure.
    private sealed record BrapiKept<T>(T? Value, DateTimeOffset At) where T : class;

    private sealed record BrapiSparkline(List<double>? Closes);

    /// A share, a fund or an index of B3, the odd lot included.
    private static bool IsB3Symbol(string canonical) => canonical == "^BVSP" || CloseOnlyIndexes.Contains(canonical) ||
        IsBrazilianExchangeTicker(canonical) || canonical.EndsWith('F') && IsBrazilianExchangeTicker(canonical[..^1]);

    private bool BrapiLeads(MarketData data, string symbol) =>
        IsB3Symbol(BrapiSymbols.Canonical(symbol)) && Sources.BrapiFirst(data);

    /// The names to ask Yahoo for. Only the older order still tries an index by its bare code.
    private static string[] FeedCandidates(string clean, bool brapiLeads) =>
        brapiLeads && CloseOnlyIndexes.Contains(BrapiSymbols.Canonical(clean)) ? [BrapiSymbols.ToYahoo(clean)] : ToYahooCandidates(clean);

    private static bool SessionOpen(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, SaoPaulo);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            local.TimeOfDay >= SessionStart && local.TimeOfDay < SessionEnd;
    }

    private bool Current<T>(BrapiKept<T> kept) where T : class
    {
        var now = _clock.GetUtcNow();
        return now - kept.At < (kept.Value is null || SessionOpen(now) ? BrapiOpenAge : BrapiClosedAge);
    }

    private BrapiKept<T>? CurrentAnswer<T>(string key) where T : class =>
        _cache.TryGetValue(key, out BrapiKept<T>? kept) && kept is not null && Current(kept) ? kept : null;

    /// The provider does not tell the session. It is the hours of the exchange, and unknown while there is
    /// no trade of the day, as on a holiday. The delay of the provider counts in the age of the price.
    private MarketClock BrapiClock(DateTimeOffset? trade, double? previous, DateTimeOffset collected)
    {
        var now = _clock.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, SaoPaulo);
        var session = SessionOpen(now) ? "REGULAR"
            : local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && local.TimeOfDay < SessionStart ? "PRE" : "CLOSED";
        if (session == "REGULAR" && (trade is null || now - trade.Value > local.TimeOfDay - SessionStart)) session = "unknown";
        return new("brapi", trade?.ToUniversalTime().ToString("O"), SaoPaulo.Id, session, collected.ToString("O"), previous > 0 ? previous : null,
            session == "REGULAR" && trade <= now && now - trade.Value <= OperationalAge);
    }

    /// The row is of the symbol asked only when both names it carries are. A renamed ticker comes with the price of another.
    private static Dictionary<string, T> RowsOf<T>(BrapiBatch<BrapiRow<T>> batch) where T : class =>
        batch.Rows.Where(r => r.Data is not null && BrapiSymbols.Canonical(r.RequestedSymbol) == BrapiSymbols.Canonical(r.Symbol))
            .GroupBy(r => BrapiSymbols.Canonical(r.Symbol), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Data!, StringComparer.Ordinal);

    private static bool Priced(string canonical, BrapiQuote quote) =>
        quote.RegularMarketPrice is > 0 and var price && double.IsFinite(price) && (canonical != "IFIX" || price >= 500);

    /// The answers that are still current and, in one go, the ones that are not. A symbol without a price is left out.
    private async Task<Dictionary<string, BrapiKept<BrapiQuote>>> ReadBrapiPricesAsync(IReadOnlyCollection<string> canonicals, CancellationToken ct)
    {
        static string Key(string canonical) => "brapi:price:" + canonical;
        var known = new Dictionary<string, BrapiKept<BrapiQuote>>(StringComparer.Ordinal);
        if (!_brapi.Configured) return known;
        var due = new List<string>();
        foreach (var canonical in canonicals)
            if (CurrentAnswer<BrapiQuote>(Key(canonical)) is { } kept) known[canonical] = kept;
            else due.Add(canonical);
        if (due.Count > 0)
        {
            var rows = RowsOf(await _brapi.QuotesAsync(due, ct));
            var now = _clock.GetUtcNow();
            foreach (var canonical in due)
                known[canonical] = _cache.Store(Key(canonical), new BrapiKept<BrapiQuote>(
                    rows.TryGetValue(canonical, out var row) && Priced(canonical, row) ? row : null, now), BrapiClosedAge);
        }
        return known.Where(k => k.Value.Value is not null).ToDictionary(StringComparer.Ordinal);
    }

    /// The last five closes, asked at most once an hour.
    private async Task<Dictionary<string, List<double>?>> ReadBrapiSparklinesAsync(IReadOnlyCollection<string> canonicals, CancellationToken ct)
    {
        static string Key(string canonical) => "brapi:sparkline:" + canonical;
        var known = new Dictionary<string, List<double>?>(StringComparer.Ordinal);
        if (!_brapi.Configured) return known;
        var due = new List<string>();
        foreach (var canonical in canonicals)
            if (_cache.TryGetValue(Key(canonical), out BrapiSparkline? kept) && kept is not null) known[canonical] = kept.Closes;
            else due.Add(canonical);
        if (due.Count == 0) return known;
        var rows = RowsOf(await _brapi.HistoryAsync(due, "5d", "1d", false, ct));
        foreach (var canonical in due)
        {
            var closes = rows.TryGetValue(canonical, out var series) ? BrapiBars(canonical, series).Select(b => b.Close).TakeLast(5).ToList() : [];
            known[canonical] = closes.Count < 2 ? null : closes;
            _cache.Store(Key(canonical), new BrapiSparkline(known[canonical]), closes.Count < 2 ? TimeSpan.FromMinutes(15) : TimeSpan.FromHours(1));
        }
        return known;
    }

    private async Task<Dictionary<string, LiveQuoteEntry>> BrapiQuotesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        var canonicals = tickers.Select(BrapiSymbols.Canonical).Distinct(StringComparer.Ordinal).ToList();
        if (canonicals.Count == 0) return [];
        var pricesTask = ReadBrapiPricesAsync(canonicals, ct);
        var sparklinesTask = ReadBrapiSparklinesAsync(canonicals, ct);
        await Task.WhenAll(pricesTask, sparklinesTask);
        var (prices, sparklines) = (await pricesTask, await sparklinesTask);
        var entries = new Dictionary<string, LiveQuoteEntry>(StringComparer.Ordinal);
        foreach (var (canonical, kept) in prices)
        {
            var quote = kept.Value!;
            entries[canonical] = new(canonical, Math.Round(quote.RegularMarketPrice!.Value, 4), Rounded(quote.RegularMarketChangePercent),
                quote.Currency ?? "BRL", "brapi", kept.At.ToString("O"))
            {
                Clock = BrapiClock(quote.RegularMarketTime, quote.RegularMarketPreviousClose, kept.At),
                Sparkline = sparklines.GetValueOrDefault(canonical)
            };
        }
        await KeepLastAsync(entries.Values, ct);
        return tickers.Where(t => entries.ContainsKey(BrapiSymbols.Canonical(t)))
            .ToDictionary(t => t, t => entries[BrapiSymbols.Canonical(t)] with { Ticker = t }, StringComparer.Ordinal);
    }

    private static double? Rounded(double? percent) => percent is { } value && double.IsFinite(value) ? Math.Round(value, 2) : null;

    private static string LastKey(string canonical) => "brapi:last:" + canonical;

    /// The last price in memory and, once a day for each ticker, in the shared store, for a process that starts without any source.
    private async Task KeepLastAsync(IEnumerable<LiveQuoteEntry> entries, CancellationToken ct)
    {
        var due = new List<LiveQuoteEntry>();
        foreach (var entry in entries)
        {
            _cache.Store(LastKey(entry.Ticker), entry, TimeSpan.FromDays(7));
            if (_sharedMarketRepository is null || !IsBrazilianExchangeTicker(entry.Ticker) ||
                _cache.TryGetValue("brapi:stored:" + entry.Ticker, out _)) continue;
            _cache.Store("brapi:stored:" + entry.Ticker, true, TimeSpan.FromHours(24));
            due.Add(entry);
        }
        if (due.Count == 0) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = limit.Token },
                async (entry, token) => await _sharedMarketRepository!.SaveCorporateEventSourcesAsync(entry.Ticker,
                    new Dictionary<string, SourceCollection> { [BrapiQuoteSource] = new(entry.UpdatedAt, Answer: JsonSerializer.Serialize(entry)) },
                    null, token));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The price is already in the answer. Only its copy for later is missing.
        }
    }

    /// The last price known, with its own date, when no source answered.
    private async Task<LiveQuoteEntry?> LastPriceAsync(string clean, CancellationToken ct)
    {
        var canonical = BrapiSymbols.Canonical(clean);
        if (!_cache.TryGetValue(LastKey(canonical), out LiveQuoteEntry? last) && _sharedMarketRepository is not null && IsBrazilianExchangeTicker(canonical))
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                var answer = (await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(canonical, limit.Token))?
                    .Sources?.GetValueOrDefault(BrapiQuoteSource)?.Answer;
                last = answer is null ? null : JsonSerializer.Deserialize<LiveQuoteEntry>(answer);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                last = null;
            }
            // Absent is remembered too: the store is not read on every poll.
            _cache.Store(LastKey(canonical), last, BrapiClosedAge);
        }
        if (last is not { Price: > 0 }) return null;
        var today = DateTimeOffset.TryParse(last.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) &&
            TimeZoneInfo.ConvertTime(at, SaoPaulo).Date == TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), SaoPaulo).Date;
        // The move of another day is not today's.
        return last with { Ticker = clean, ChangePct = today ? last.ChangePct : null, Clock = Aged(last.Clock) };
    }

    private MarketClock? Aged(MarketClock? clock) => clock is not { Operational: true } ||
        DateTimeOffset.TryParse(clock.TradedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var trade) &&
        _clock.GetUtcNow() - trade <= OperationalAge && SessionOpen(_clock.GetUtcNow()) ? clock : clock with { Operational = false };

    /// The bars in time order. Close is adjusted by splits and not by dividends, the scale of the feed.
    /// An index that only has the close is flat at it; a share without one of the four prices has no bar.
    private static List<CandleBar> BrapiBars(string canonical, BrapiSeries series)
    {
        static bool Valid(double? price) => price is > 0 and var value && double.IsFinite(value);
        var bars = new SortedDictionary<long, CandleBar>();
        foreach (var bar in series.HistoricalDataPrice ?? [])
        {
            if (bar.Date is <= 0 or >= 253402300800 || !Valid(bar.Close) || canonical == "IFIX" && bar.Close < 500) continue;
            var close = Math.Round(bar.Close!.Value, 4);
            var whole = Valid(bar.Open) && Valid(bar.High) && Valid(bar.Low);
            if (!whole && !CloseOnlyIndexes.Contains(canonical)) continue;
            var volume = bar.Volume is >= 0 and var units && double.IsFinite(units) ? (long)Math.Round(units) : 0L;
            bars[bar.Date] = whole
                ? new(bar.Date, Math.Round(bar.Open!.Value, 4), Math.Round(bar.High!.Value, 4), Math.Round(bar.Low!.Value, 4), close, volume)
                : new(bar.Date, close, close, close, close, volume);
        }
        return [.. bars.Values];
    }

    /// The provider has seven days of intraday, and none for an index that only closes.
    private bool BrapiHasInterval(string canonical, string range, string interval)
    {
        if (!IntradayIntervals.Contains(interval)) return true;
        var today = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), SaoPaulo);
        return !CloseOnlyIndexes.Contains(canonical) && (range is "1d" or "5d" || range == "ytd" && today.DayOfYear <= 7);
    }

    private static string CandlesKey(string clean, string range, string interval) => $"brapi:candles:{clean}|{range}|{interval}";

    /// Daily when the provider does not have the interval asked: the app refuses that series, so the feed is asked before.
    /// Without the price the series is not kept: it would be served to who needs it.
    private async Task<CandleResponsePayload?> BrapiCandlesAsync(string clean, string range, string interval, bool priced, CancellationToken ct)
    {
        if (!_brapi.Configured) return null;
        var key = CandlesKey(clean, range, interval);
        if (CurrentAnswer<CandleResponsePayload>(key) is { } kept)
            return kept.Value is null ? null : kept.Value with { Clock = Aged(kept.Value.Clock) };
        var canonical = BrapiSymbols.Canonical(clean);
        var used = BrapiHasInterval(canonical, range, interval) ? interval : "1d";
        var historyTask = _brapi.HistoryAsync([canonical], range, used, used == "1d", ct);
        var pricesTask = priced ? ReadBrapiPricesAsync([canonical], ct) : Task.FromResult(new Dictionary<string, BrapiKept<BrapiQuote>>());
        await Task.WhenAll(historyTask, pricesTask);
        var bars = RowsOf(await historyTask).TryGetValue(canonical, out var series) ? BrapiBars(canonical, series) : [];
        var quote = (await pricesTask).GetValueOrDefault(canonical)?.Value;
        var now = _clock.GetUtcNow();
        var payload = bars.Count == 0 ? null : new CandleResponsePayload(clean, canonical, quote?.LongName ?? quote?.ShortName ?? canonical,
            "B3", quote?.Currency ?? "BRL", quote?.RegularMarketPrice is { } price ? Math.Round(price, 4) : null,
            quote?.RegularMarketPreviousClose is > 0 and var previous ? previous : null, Rounded(quote?.RegularMarketChangePercent),
            quote?.RegularMarketDayHigh, quote?.RegularMarketDayLow, range, used, IntradayIntervals.Contains(used), bars, now.ToString("O"))
        {
            Clock = BrapiClock(quote?.RegularMarketTime, quote?.RegularMarketPreviousClose, now),
            SeriesChangePct = Change(bars[^1].Close, bars[0].Close)
        };
        if (payload is null || priced) _cache.Store(key, new BrapiKept<CandleResponsePayload>(payload, now), BrapiClosedAge);
        if (payload is not null && priced) _cache.Store(key + ":last", payload, TimeSpan.FromHours(24));
        return payload;
    }

    private CandleResponsePayload? LastCandles(string clean, string range, string interval) =>
        _cache.TryGetValue(CandlesKey(clean, range, interval) + ":last", out CandleResponsePayload? last) && last is not null
            ? last with { Clock = Aged(last.Clock) } : null;
}
