using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

// Prices and candles of B3 when brapi is the first source.
public sealed partial class MarketProxyService
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    /// How long a failure waits to be asked again, and a price that is absent in the shared store to be read again.
    private static readonly TimeSpan BrapiRetryAge = TimeSpan.FromSeconds(120), AbsentAge = TimeSpan.FromMinutes(30);
    /// The provider takes a moment to publish after the turn of its interval.
    private static readonly TimeSpan BrapiLag = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OperationalAge = TimeSpan.FromMinutes(30);

    /// The provider has only the close of the day for these, and their bare codes are other assets abroad.
    private static readonly HashSet<string> CloseOnlyIndexes = new(StringComparer.Ordinal) { "IFIX", "IDIV", "SMLL" };

    /// What the provider answered and when. A null value is an answer without the symbol, or a failure.
    private sealed record BrapiKept<T>(T? Value, DateTimeOffset At, bool Failed = false) where T : class;

    /// The series as it came, and the price read with it. The price in force is put over it when it is served.
    private sealed record BrapiCandles(CandleResponsePayload Series, BrapiKept<BrapiQuote>? Quote);

    /// Readers of the same symbol at the same time wait for one request. Who leaves does not stop it for the others.
    private sealed class SharedReads<T> where T : class
    {
        private readonly Lock _turn = new();
        private readonly Dictionary<string, Task<Dictionary<string, T>>> _running = new(StringComparer.Ordinal);

        /// What is kept, what another reader is already asking and, in one go, the rest. Collect keeps what it reads.
        public async Task<Dictionary<string, T>> ReadAsync(IReadOnlyCollection<string> keys, Func<string, T?> kept,
            Func<List<string>, Task<Dictionary<string, T>>> collect, CancellationToken ct)
        {
            var known = new Dictionary<string, T>(StringComparer.Ordinal);
            var waits = new Dictionary<string, Task<Dictionary<string, T>>>(StringComparer.Ordinal);
            lock (_turn)
            {
                var due = new List<string>();
                foreach (var key in keys)
                    if (kept(key) is { } value) known[key] = value;
                    else if (_running.TryGetValue(key, out var other)) waits[key] = other;
                    else due.Add(key);
                if (due.Count > 0)
                {
                    var mine = Task.Run(async () =>
                    {
                        try { return await collect(due); }
                        finally { lock (_turn) foreach (var key in due) _running.Remove(key); }
                    }, CancellationToken.None);
                    foreach (var key in due) waits[key] = _running[key] = mine;
                }
            }
            foreach (var (key, wait) in waits)
                if ((await wait.WaitAsync(ct)).TryGetValue(key, out var value)) known[key] = value;
            return known;
        }
    }

    private readonly SharedReads<BrapiKept<BrapiQuote>> _priceReads = new();
    private readonly SharedReads<BrapiKept<List<double>>> _sparklineReads = new();
    private readonly SharedReads<BrapiKept<BrapiCandles>> _candleReads = new();

    /// A share, a fund or an index of B3, the odd lot included.
    internal static bool IsB3Symbol(string canonical) => canonical == "^BVSP" || CloseOnlyIndexes.Contains(canonical) ||
        IsBrazilianExchangeTicker(canonical) || canonical.EndsWith('F') && IsBrazilianExchangeTicker(canonical[..^1]);

    private bool BrapiLeads(MarketData data, string symbol) =>
        IsB3Symbol(BrapiSymbols.Canonical(symbol)) && Sources.BrapiFirst(data);

    /// The names to ask Yahoo for. Only the older order still tries an index by its bare code.
    private static string[] FeedCandidates(string clean, bool brapiLeads) =>
        brapiLeads && CloseOnlyIndexes.Contains(BrapiSymbols.Canonical(clean)) ? [BrapiSymbols.ToYahoo(clean)] : ToYahooCandidates(clean);

    private bool SessionOpen(DateTimeOffset now) => _sessions.At(Market.B3, now).Open;

    /// The end of the interval of the provider an instant is in. What is read in the same one is due together.
    private static DateTimeOffset WindowEnd(DateTimeOffset at, TimeSpan size) =>
        at + (size - TimeSpan.FromTicks(TimeZoneInfo.ConvertTime(at, SaoPaulo).TimeOfDay.Ticks % size.Ticks)) + BrapiLag;

    /// Always from the settings in force, so that a change is worth for what is already kept.
    private DateTimeOffset Due<T>(BrapiKept<T> kept, string openKey) where T : class
    {
        if (kept.Failed) return kept.At + BrapiRetryAge;
        var market = _sessions.At(Market.B3, kept.At);
        if (market.Open) return WindowEnd(kept.At, _settings.Seconds(openKey));
        var closed = kept.At + _settings.Seconds("market.quote.closedSeconds");
        return market.NextChangeAt < closed ? market.NextChangeAt.Value : closed;
    }

    private DateTimeOffset PriceDue(BrapiKept<BrapiQuote> kept) => Due(kept, "market.quote.openSeconds");

    /// The days that are over do not change: with the exchange closed the series is good until it opens.
    private DateTimeOffset CandlesDue(BrapiKept<BrapiCandles> kept)
    {
        if (kept.Value is not { Series.IsIntraday: false }) return Due(kept, "market.candles.intradaySeconds");
        var market = _sessions.At(Market.B3, kept.At);
        return !market.Open && market.NextChangeAt is { } opening ? opening : kept.At + _settings.Seconds("market.candles.dailyOpenSeconds");
    }

    private BrapiKept<T>? Kept<T>(string key, Func<BrapiKept<T>, DateTimeOffset> due) where T : class =>
        _cache.TryGetValue(key, out BrapiKept<T>? kept) && kept is not null && _clock.GetUtcNow() < due(kept) ? kept : null;

    private void Keep<T>(string key, BrapiKept<T> kept, TimeSpan age) where T : class =>
        _cache.Store(key, kept, age > TimeSpan.Zero ? age : TimeSpan.FromSeconds(1));

    /// The provider does not tell the session. It is the state of the exchange, and unknown while there is
    /// no trade of the day. The delay of the provider counts in the age of the price.
    private MarketClock BrapiClock(DateTimeOffset? trade, double? previous, DateTimeOffset collected)
    {
        var now = _clock.GetUtcNow();
        var market = _sessions.At(Market.B3, now);
        var session = market.Open ? trade is null || trade < market.OpenedAt ? "unknown" : "REGULAR"
            : market.NextChangeAt is { } opening && TradingSessions.DayOf(opening) == TradingSessions.DayOf(now) ? "PRE" : "CLOSED";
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

    private static string PriceKey(string canonical) => "brapi:price:" + canonical;

    /// The answers that are still current and, in one go, the ones that are not. A symbol without a price is left out.
    private async Task<Dictionary<string, BrapiKept<BrapiQuote>>> ReadBrapiPricesAsync(IReadOnlyCollection<string> canonicals, CancellationToken ct)
    {
        if (!_brapi.Configured) return [];
        var known = await _priceReads.ReadAsync(canonicals, c => Kept<BrapiQuote>(PriceKey(c), PriceDue), async due =>
        {
            var batch = await _brapi.QuotesAsync(due, CancellationToken.None);
            var rows = RowsOf(batch);
            var failed = batch.Failed.ToHashSet(StringComparer.Ordinal);
            var now = _clock.GetUtcNow();
            var read = due.ToDictionary(c => c, c => new BrapiKept<BrapiQuote>(
                rows.TryGetValue(c, out var row) && Priced(c, row) ? row : null, now, failed.Contains(c)), StringComparer.Ordinal);
            // Past its time a price still goes over a daily series that is kept for longer.
            var after = _settings.Seconds("market.candles.dailyOpenSeconds");
            foreach (var (canonical, kept) in read) Keep(PriceKey(canonical), kept, PriceDue(kept) - now + after);
            return read;
        }, ct);
        return known.Where(k => k.Value.Value is not null).ToDictionary(StringComparer.Ordinal);
    }

    /// The last five closes. With less than two they are asked again sooner.
    private async Task<Dictionary<string, List<double>?>> ReadBrapiSparklinesAsync(IReadOnlyCollection<string> canonicals, CancellationToken ct)
    {
        static string Key(string canonical) => "brapi:sparkline:" + canonical;
        DateTimeOffset SparklineDue(BrapiKept<List<double>> kept) =>
            kept.At + (kept.Value is null ? TimeSpan.FromMinutes(15) : _settings.Seconds("market.sparklineSeconds"));
        if (!_brapi.Configured) return [];
        var known = await _sparklineReads.ReadAsync(canonicals, c => Kept<List<double>>(Key(c), SparklineDue), async due =>
        {
            var rows = RowsOf(await _brapi.HistoryAsync(due, "5d", "1d", false, CancellationToken.None));
            var now = _clock.GetUtcNow();
            var read = new Dictionary<string, BrapiKept<List<double>>>(StringComparer.Ordinal);
            foreach (var canonical in due)
            {
                var closes = rows.TryGetValue(canonical, out var series) ? BrapiBars(canonical, series).Select(b => b.Close).TakeLast(5).ToList() : [];
                var kept = read[canonical] = new(closes.Count < 2 ? null : closes, now);
                Keep(Key(canonical), kept, SparklineDue(kept) - now);
            }
            return read;
        }, ct);
        return known.ToDictionary(k => k.Key, k => k.Value.Value, StringComparer.Ordinal);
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
            _cache.Store(LastKey(canonical), last, AbsentAge);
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

    private static string CandlesKey(string canonical, string range, string interval) => $"brapi:candles:{canonical}|{range}|{interval}";

    /// Daily when the provider does not have the interval asked: the app refuses that series, so the feed is asked before.
    /// Without the price the series is not kept: it would be served to who needs it.
    private async Task<CandleResponsePayload?> BrapiCandlesAsync(string clean, string range, string interval, bool priced, CancellationToken ct)
    {
        if (!_brapi.Configured) return null;
        var canonical = BrapiSymbols.Canonical(clean);
        var key = CandlesKey(canonical, range, interval);
        // Apart from the others: who needs the price cannot wait for a series without it.
        var asked = priced ? key : key + ":unpriced";
        var read = await _candleReads.ReadAsync([asked], _ => Kept<BrapiCandles>(key, CandlesDue), async _ =>
            new(StringComparer.Ordinal) { [asked] = await CollectCandlesAsync(canonical, range, interval, key, priced) }, ct);
        if (read[asked].Value is not { } candles) return null;
        return priced ? Served(clean, canonical, candles) : candles.Series with { Symbol = clean };
    }

    private async Task<BrapiKept<BrapiCandles>> CollectCandlesAsync(string canonical, string range, string interval, string key, bool priced)
    {
        var used = BrapiHasInterval(canonical, range, interval) ? interval : "1d";
        var historyTask = _brapi.HistoryAsync([canonical], range, used, used == "1d", CancellationToken.None);
        var pricesTask = priced ? ReadBrapiPricesAsync([canonical], CancellationToken.None) : Task.FromResult(new Dictionary<string, BrapiKept<BrapiQuote>>());
        await Task.WhenAll(historyTask, pricesTask);
        var history = await historyTask;
        var bars = RowsOf(history).TryGetValue(canonical, out var series) ? BrapiBars(canonical, series) : [];
        var price = (await pricesTask).GetValueOrDefault(canonical);
        var quote = price?.Value;
        var now = _clock.GetUtcNow();
        var kept = new BrapiKept<BrapiCandles>(bars.Count == 0 ? null : new(new CandleResponsePayload(canonical, canonical,
            quote?.LongName ?? quote?.ShortName ?? canonical, "B3", quote?.Currency ?? "BRL", null, null, null, null, null,
            range, used, IntradayIntervals.Contains(used), bars, now.ToString("O"))
        {
            Clock = BrapiClock(null, null, now),
            SeriesChangePct = Change(bars[^1].Close, bars[0].Close)
        }, price), now, history.Failed.Count > 0);
        if (kept.Value is null || priced) Keep(key, kept, CandlesDue(kept) - now);
        if (kept.Value is not null && priced) _cache.Store(key + ":last", kept.Value, TimeSpan.FromHours(24));
        return kept;
    }

    /// The series with the last price kept, which may be newer than the one it was read with. It asks for nothing.
    private CandleResponsePayload Served(string clean, string canonical, BrapiCandles candles)
    {
        var series = candles.Series with { Symbol = clean };
        var price = _cache.TryGetValue(PriceKey(canonical), out BrapiKept<BrapiQuote>? last) && last?.Value is not null &&
            !(last.At < candles.Quote?.At) ? last : candles.Quote;
        if (price?.Value is not { } quote) return series;
        var bars = series.IsIntraday ? series.Bars : WithDay(series.Bars, series.Interval, quote, _sessions.Before);
        return series with
        {
            RegularMarketPrice = Math.Round(quote.RegularMarketPrice!.Value, 4),
            PreviousClose = quote.RegularMarketPreviousClose is > 0 and var previous ? previous : null,
            ChangePct = Rounded(quote.RegularMarketChangePercent),
            DayHigh = quote.RegularMarketDayHigh,
            DayLow = quote.RegularMarketDayLow,
            Bars = bars,
            Clock = BrapiClock(quote.RegularMarketTime, quote.RegularMarketPreviousClose, price.At),
            SeriesChangePct = Change(bars[^1].Close, bars[0].Close)
        };
    }

    /// The bar of the day with the price of the quote. When the series was read before the first trade the bar is added,
    /// and only right after the session before it: a series that is behind is not completed.
    private static List<CandleBar> WithDay(List<CandleBar> bars, string interval, BrapiQuote quote, Func<DateOnly, DateOnly> before)
    {
        if (quote.RegularMarketTime is not { } trade) return bars;
        var (day, last) = (TradingSessions.DayOf(trade), bars[^1]);
        var barDay = TradingSessions.DayOf(DateTimeOffset.FromUnixTimeSeconds(last.Time));
        static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var price = Math.Round(quote.RegularMarketPrice!.Value, 4);
        double Top(double other) => Math.Max(price, Math.Max(other, Math.Round(quote.RegularMarketDayHigh ?? price, 4)));
        double Bottom(double other) => Math.Min(price, Math.Min(other, quote.RegularMarketDayLow is > 0 and var low ? Math.Round(low, 4) : price));
        var volume = quote.RegularMarketVolume is >= 0 and var units && double.IsFinite(units) ? (long)Math.Round(units) : 0L;
        var same = interval switch
        {
            "1d" => day == barDay,
            "1wk" => Monday(day) == Monday(barDay),
            _ => (day.Year, day.Month) == (barDay.Year, barDay.Month)
        };
        if (same)
        {
            // An index that only has the close stays flat at it.
            var flat = last.Open == last.Close && last.High == last.Close && last.Low == last.Close;
            return [.. bars[..^1], flat ? new(last.Time, price, price, price, price, last.Volume)
                : new(last.Time, last.Open, Top(last.High), Bottom(last.Low), price, interval == "1d" ? Math.Max(last.Volume, volume) : last.Volume)];
        }
        if (interval != "1d" || quote.RegularMarketOpen is not > 0 || before(day) != barDay) return bars;
        var open = Math.Round(quote.RegularMarketOpen.Value, 4);
        return [.. bars, new(last.Time + (day.DayNumber - barDay.DayNumber) * 86400L, open, Top(open), Bottom(open), price, volume)];
    }

    private CandleResponsePayload? LastCandles(string clean, string range, string interval)
    {
        var canonical = BrapiSymbols.Canonical(clean);
        return _cache.TryGetValue(CandlesKey(canonical, range, interval) + ":last", out BrapiCandles? last) && last is not null
            ? Served(clean, canonical, last) : null;
    }
}
