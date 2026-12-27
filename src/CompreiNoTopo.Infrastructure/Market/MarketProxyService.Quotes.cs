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

        await Parallel.ForEachAsync(tickers.Distinct(StringComparer.OrdinalIgnoreCase), new ParallelOptions
        {
            MaxDegreeOfParallelism = 6,
            CancellationToken = ct
        }, async (rawTicker, token) =>
        {
            var clean = rawTicker.Trim().ToUpperInvariant();
            if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return;

            var cacheKey = $"quote:{clean}";
            if (_cache.TryGetValue(cacheKey, out LiveQuoteEntry? cached) && cached is not null)
            {
                lock (result) result[clean] = cached;
                return;
            }

            var isIfix = clean is "IFIX" or "^IFIX" or "IFIX.SA";
            if (isIfix)
            {
                using var brapiIfix = await FetchBrapiIndexQuoteAsync("IFIX", token);
                var ifixPrice = brapiIfix is null
                    ? null
                    : GetNullableDouble(brapiIfix.RootElement, "regularMarketPrice");
                if (ifixPrice is >= 500)
                {
                    var chg = GetNullableDouble(brapiIfix!.RootElement, "regularMarketChangePercent");
                    var entry = new LiveQuoteEntry(
                        clean,
                        Math.Round(ifixPrice.Value, 4),
                        chg is not null ? Math.Round(chg.Value, 2) : null,
                        "BRL",
                        "brapi",
                        DateTimeOffset.UtcNow.ToString("O"));
                    entry = Stamp(entry, brapiIfix!.RootElement) with { Sparkline = QuoteSparkline(brapiIfix.RootElement) };
                    _cache.Store(cacheKey, entry, TimeSpan.FromSeconds(12));
                    lock (result) result[clean] = entry;
                    return;
                }
            }

            foreach (var yahooSym in ToYahooCandidates(clean))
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
                _cache.Store(cacheKey, entry, TimeSpan.FromSeconds(12));
                lock (result) result[clean] = entry;
                return;
            }

            if (isIfix) return;

            // Brapi fallback for B3 tickers
            using var brapi = await FetchBrapiDetailedQuoteAsync(clean, token);
            if (brapi is not null)
            {
                var bp = GetNullableDouble(brapi.RootElement, "regularMarketPrice");
                if (bp is > 0)
                {
                    var chg = GetNullableDouble(brapi.RootElement, "regularMarketChangePercent");
                    var entry = new LiveQuoteEntry(
                        clean,
                        Math.Round(bp.Value, 4),
                        chg is not null ? Math.Round(chg.Value, 2) : null,
                        "BRL",
                        "brapi",
                        DateTimeOffset.UtcNow.ToString("O"));
                    entry = Stamp(entry, brapi.RootElement) with { Sparkline = QuoteSparkline(brapi.RootElement) };
                    _cache.Store(cacheKey, entry, TimeSpan.FromSeconds(12));
                    lock (result) result[clean] = entry;
                }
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
            var series = await GetCandlesAsync(symbol, "1y", "1d", ct);
            ct.ThrowIfCancellationRequested();
            if (series is { Bars.Count: > 0, IsIntraday: false, Interval: "1d" } &&
                series.ResolvedSymbol == symbol &&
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

    public async Task<CandleResponsePayload?> GetCandlesAsync(
        string symbol,
        string range,
        string interval,
        CancellationToken ct)
    {
        var clean = symbol.Trim().ToUpperInvariant();
        var cacheKey = $"candles:{clean}|{range}|{interval}";
        if (_cache.TryGetValue(cacheKey, out CandleResponsePayload? cached) && cached is not null)
        {
            return cached;
        }

        var isIfix = clean is "IFIX" or "^IFIX" or "IFIX.SA";
        foreach (var yahooSym in ToYahooCandidates(clean))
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
            var ttl = IntradayIntervals.Contains(interval) ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(60);
            _cache.Store(cacheKey, payload, ttl);
            return payload;
        }

        if (isIfix)
        {
            var brapiCandles = await FetchBrapiIndexCandlesAsync(clean, range, interval, ct);
            if (brapiCandles is not null)
            {
                var ttl = IntradayIntervals.Contains(interval) ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(60);
                _cache.Store(cacheKey, brapiCandles, ttl);
                return brapiCandles;
            }
        }

        return null;
    }
}
