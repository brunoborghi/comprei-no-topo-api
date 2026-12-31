using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class MarketProxyService
{
    public async Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct)
    {
        var result = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);

        var due = new List<string>();
        foreach (var asked in tickers.Select(t => t.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal))
            if (IsSafeSymbol(asked) && !IsNonExchangeTicker(asked) && BrapiLeads(MarketData.Quote, asked)) due.Add(asked);
        foreach (var (asked, quote) in await BrapiQuotesAsync(due, ct)) result[asked] = quote;

        await Parallel.ForEachAsync(tickers.Distinct(StringComparer.OrdinalIgnoreCase), new ParallelOptions
        {
            MaxDegreeOfParallelism = 6,
            CancellationToken = ct
        }, async (rawTicker, token) =>
        {
            var clean = rawTicker.Trim().ToUpperInvariant();
            if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return;
            lock (result) if (result.ContainsKey(clean)) return;

            var cacheKey = $"quote:{clean}";
            if (_cache.TryGetValue(cacheKey, out LiveQuoteEntry? cached) && cached is not null)
            {
                lock (result) result[clean] = cached;
                return;
            }

            var brapiLeads = BrapiLeads(MarketData.Quote, clean);
            var isIfix = clean is "IFIX" or "^IFIX" or "IFIX.SA";
            foreach (var yahooSym in FeedCandidates(clean, brapiLeads))
            {
                using var doc = await FetchYahooChartAsync(yahooSym, "5d", "1d", includeEvents: false, token);
                if (doc is null) continue;

                if (!TryGetChartResult0(doc.RootElement, out var res0) ||
                    !res0.TryGetProperty("meta", out var meta)) continue;

                var price = GetNullableDouble(meta, "regularMarketPrice");
                if (price is null || price <= 0) continue;
                if (isIfix && price < 500) continue;

                var prev = GetNullableDouble(meta, "previousClose");
                double? changePct = prev is > 0
                    ? Math.Round(((price.Value - prev.Value) / prev.Value) * 100d, 2)
                    : null;
                var currency = string.Equals(GetString(meta, "currency"), "BRL", StringComparison.OrdinalIgnoreCase)
                    ? "BRL"
                    : "USD";

                var entry = new LiveQuoteEntry(
                    clean,
                    Math.Round(price.Value, 4),
                    changePct,
                    currency,
                    "yahoo",
                    DateTimeOffset.UtcNow.ToString("O"));

                entry = Stamp(entry, meta, res0) with { Sparkline = QuoteSparkline(res0) };
                _cache.Store(cacheKey, entry, _settings.Seconds("market.yahoo.quoteSeconds"));
                lock (result) result[clean] = entry;
                return;
            }

            if (brapiLeads)
            {
                if (await LastPriceAsync(clean, token) is { } last)
                    lock (result) result[clean] = last;
                return;
            }

            if (isIfix)
            {
                if (await BrapiIndexQuoteAsync(clean, token) is { } index)
                {
                    _cache.Store(cacheKey, index, _settings.Seconds("market.yahoo.quoteSeconds"));
                    lock (result) result[clean] = index;
                }
                return;
            }

            // Brapi fallback for B3 tickers
            if (await BrapiQuoteAsync(clean, token) is { } brapi)
            {
                _cache.Store(cacheKey, brapi, _settings.Seconds("market.yahoo.quoteSeconds"));
                lock (result) result[clean] = brapi;
            }
        });

        return result;
    }

    // Reuse the quote response. Never turn a spot price into a fictitious series.
    private static List<double>? QuoteSparkline(JsonElement payload)
    {
        var points = new SortedDictionary<long, double>();
        void Add(JsonElement time, JsonElement close)
        {
            if (time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var timestamp) &&
                timestamp is > 0 and < 253402300800 && close.ValueKind == JsonValueKind.Number &&
                close.TryGetDouble(out var value) && double.IsFinite(value) && value > 0)
                points[timestamp] = value;
        }

        if (payload.TryGetProperty("timestamp", out var times) && times.ValueKind == JsonValueKind.Array &&
            payload.TryGetProperty("indicators", out var indicators) && indicators.ValueKind == JsonValueKind.Object &&
            indicators.TryGetProperty("quote", out var quotes) && quotes.ValueKind == JsonValueKind.Array &&
            quotes.GetArrayLength() > 0 && quotes[0].ValueKind == JsonValueKind.Object &&
            quotes[0].TryGetProperty("close", out var closes) && closes.ValueKind == JsonValueKind.Array)
        {
            foreach (var (time, close) in times.EnumerateArray().Zip(closes.EnumerateArray())) Add(time, close);
        }
        else if (payload.TryGetProperty("historicalDataPrice", out var history) && history.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in history.EnumerateArray())
                if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("date", out var time) &&
                    row.TryGetProperty("close", out var close)) Add(time, close);
        }

        return points.Count < 2 ? null : points.Values.TakeLast(5).ToList();
    }

    public async Task<CandleResponsePayload?> GetDailyHistoryAsync(string symbol, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = $"twr:history:{symbol}";
        var previous = _cache.Get<CandleResponsePayload>(key);
        if (previous != null && _cache.Get<bool>(key + ":fresh")) return previous;
        try
        {
            // A coin has no other daily source and no split: its history goes back to the purchase.
            var range = symbol.EndsWith("-USD", StringComparison.Ordinal) ? "5y" : "1y";
            var series = await ReadCandlesAsync(symbol, range, "1d", MarketData.Candles, false, ct);
            ct.ThrowIfCancellationRequested();
            if (series is { Bars.Count: > 0, IsIntraday: false, Interval: "1d" } &&
                (symbol.EndsWith(".SA", StringComparison.Ordinal)
                    ? BrapiSymbols.Canonical(series.ResolvedSymbol) == BrapiSymbols.Canonical(symbol) : series.ResolvedSymbol == symbol) &&
                series.Currency == (symbol.EndsWith(".SA", StringComparison.Ordinal) ? "BRL" : "USD") &&
                series.Bars.Any(b => b.Close > 0 && double.IsFinite(b.Close)))
            {
                _cache.Store(key, series, TimeSpan.FromDays(7));
                _cache.Store(key + ":fresh", true, TimeSpan.FromHours(1));
                return series;
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is HttpRequestException or JsonException or InvalidDataException or TimeoutException or OperationCanceledException)
        { }
        ct.ThrowIfCancellationRequested();
        return previous;
    }

    public Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) =>
        ReadCandlesAsync(symbol, range, interval, MarketData.Candles, true, ct);

    /// After the session the feed adds the last price as one more bar, with no volume and four equal prices. It is the
    /// closing auction, so it closes the bar before it. While the session is open that bar is the current price, and a
    /// market without a close, as of coins, has no auction: both stay.
    private static void JoinClosingAuction(List<CandleBar> bars, JsonElement meta)
    {
        if (bars.Count < 2 || bars[^1] is not { Volume: 0 } auction || bars[^2] is not { } last ||
            auction.Open != auction.Close || auction.High != auction.Close || auction.Low != auction.Close ||
            GetString(meta, "exchangeTimezoneName") is not { Length: > 0 } name || !TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone) ||
            !meta.TryGetProperty("currentTradingPeriod", out var periods) || periods.ValueKind != JsonValueKind.Object ||
            !periods.TryGetProperty("regular", out var session) || session.ValueKind != JsonValueKind.Object ||
            GetNullableDouble(session, "start") is not (> 0 and < 253402300800 and var start) ||
            GetNullableDouble(session, "end") is not (> 0 and < 253402300800 and var end) || end <= start || end - start > 82800) return;
        DateTime Local(double seconds) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)seconds), zone).DateTime;
        // The period may already be the one of the next session, so only its time of day is used.
        var at = Local(auction.Time);
        if (Local(last.Time).Date != at.Date || at.TimeOfDay < Local(end).TimeOfDay) return;
        bars[^2] = last with { Close = auction.Close, High = Math.Max(last.High, auction.Close), Low = Math.Min(last.Low, auction.Close) };
        bars.RemoveAt(bars.Count - 1);
    }

    /// Data tells what the series is for, which decides the source asked first. Priced asks for the current price too.
    private async Task<CandleResponsePayload?> ReadCandlesAsync(
        string symbol,
        string range,
        string interval,
        MarketData data,
        bool priced,
        CancellationToken ct)
    {
        var clean = symbol.Trim().ToUpperInvariant();
        var cacheKey = $"candles:{clean}|{range}|{interval}";
        if (_cache.TryGetValue(cacheKey, out CandleResponsePayload? cached) && cached is not null)
        {
            return cached;
        }

        var brapiLeads = BrapiLeads(data, clean);
        var brapiHasInterval = brapiLeads && BrapiHasInterval(BrapiSymbols.Canonical(clean), range, interval);
        if (brapiHasInterval && await BrapiCandlesAsync(clean, range, interval, priced, ct) is { } brapi) return brapi;

        var isIfix = clean is "IFIX" or "^IFIX" or "IFIX.SA";
        foreach (var yahooSym in FeedCandidates(clean, brapiLeads))
        {
            using var doc = await FetchYahooChartAsync(yahooSym, range, interval, includeEvents: false, ct);
            if (doc is null || !TryGetChartResult0(doc.RootElement, out var res0)) continue;
            if (isIfix &&
                res0.TryGetProperty("meta", out var ifixMeta) &&
                (GetNullableDouble(ifixMeta, "regularMarketPrice") ?? 0) < 500)
            {
                continue;
            }

            if (!res0.TryGetProperty("timestamp", out var tsEl) || tsEl.ValueKind != JsonValueKind.Array) continue;
            if (!res0.TryGetProperty("indicators", out var indEl) ||
                !indEl.TryGetProperty("quote", out var qArr) ||
                qArr.ValueKind != JsonValueKind.Array || qArr.GetArrayLength() == 0) continue;

            var quoteEl = qArr[0];
            var opens = ReadDoubleArray(quoteEl, "open");
            var highs = ReadDoubleArray(quoteEl, "high");
            var lows = ReadDoubleArray(quoteEl, "low");
            var closes = ReadDoubleArray(quoteEl, "close");
            var vols = ReadDoubleArray(quoteEl, "volume");

            var dedup = new SortedDictionary<long, CandleBar>();
            var len = tsEl.GetArrayLength();
            for (var i = 0; i < len; i++)
            {
                if (tsEl[i].ValueKind != JsonValueKind.Number) continue;
                var ts = tsEl[i].GetInt64();
                var o = i < opens.Count ? opens[i] : null;
                var h = i < highs.Count ? highs[i] : null;
                var l = i < lows.Count ? lows[i] : null;
                var c = i < closes.Count ? closes[i] : null;
                var v = i < vols.Count ? vols[i] : null;

                if (o is not > 0 || h is not > 0 || l is not > 0 || c is not > 0) continue;

                dedup[ts] = new CandleBar(
                    ts,
                    Math.Round(o.Value, 4),
                    Math.Round(h.Value, 4),
                    Math.Round(l.Value, 4),
                    Math.Round(c.Value, 4),
                    v is >= 0 ? (long)Math.Round(v.Value) : 0L);
            }

            if (dedup.Count == 0) continue;
            var bars = dedup.Values.ToList();
            if (isIfix && bars[^1].Close < 500) continue;

            res0.TryGetProperty("meta", out var meta);
            if (IntradayIntervals.Contains(interval)) JoinClosingAuction(bars, meta);

            double? regularMarketPrice = GetNullableDouble(meta, "regularMarketPrice") is > 0 and var rmp
                ? Math.Round(rmp, 4)
                : null;
            var previousClose = GetNullableDouble(meta, "previousClose");
            double? changePct = Change(regularMarketPrice, previousClose);

            var payload = new CandleResponsePayload(
                clean,
                GetString(meta, "symbol") ?? yahooSym,
                GetString(meta, "longName") ?? GetString(meta, "shortName") ?? clean,
                GetString(meta, "exchangeName") ?? (yahooSym.EndsWith(".SA", StringComparison.Ordinal) ? "B3" : "Mercado"),
                GetString(meta, "currency") ?? (yahooSym.EndsWith(".SA", StringComparison.Ordinal) ? "BRL" : "USD"),
                regularMarketPrice,
                previousClose,
                changePct,
                GetNullableDouble(meta, "regularMarketDayHigh"),
                GetNullableDouble(meta, "regularMarketDayLow"),
                range,
                interval,
                IntradayIntervals.Contains(interval),
                bars,
                DateTimeOffset.UtcNow.ToString("O"));

            payload = Stamp(payload, meta, "yahoo");
            var ttl = _settings.Seconds(IntradayIntervals.Contains(interval) ? "market.yahoo.quoteSeconds" : "market.yahoo.candlesSeconds");
            _cache.Store(cacheKey, payload, ttl);
            return payload;
        }

        if (brapiLeads)
            return (brapiHasInterval ? null : await BrapiCandlesAsync(clean, range, interval, priced, ct)) ?? LastCandles(clean, range, interval);

        if (isIfix)
        {
            // The feed is retried on its usual cadence; the provider answers, or fails, once per interval.
            var fallbackKey = cacheKey + ":brapi";
            if (!_cache.TryGetValue(fallbackKey, out CandleResponsePayload? brapiCandles))
                brapiCandles = _cache.Store(fallbackKey, await FetchBrapiIndexCandlesAsync(clean, range, interval, ct), BrapiIndexTtl);
            if (brapiCandles is not null)
            {
                _cache.Store(cacheKey, brapiCandles, _settings.Seconds("market.yahoo.candlesSeconds"));
                return brapiCandles;
            }
        }

        return null;
    }
}
