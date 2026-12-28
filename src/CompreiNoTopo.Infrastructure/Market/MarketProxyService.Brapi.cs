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
    private static readonly TimeSpan BrapiIndexTtl = TimeSpan.FromMinutes(30);
    private const string BrapiTierKey = "brapi:tier";

    private static string BrapiPauseKey(bool authorized) => authorized ? "brapi:paused:token" : "brapi:paused:open";

    internal bool BrapiPaused(bool authorized) => _cache.TryGetValue(BrapiPauseKey(authorized), out _);

    /// Every request to the provider goes through here. The key travels only in the header,
    /// and a refusal for quota silences the provider until the time it gave.
    private async Task<HttpResponseMessage?> SendBrapiAsync(string url, bool authorized, CancellationToken ct)
    {
        if (BrapiPaused(authorized)) return null;
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (authorized && _brapiToken() is { } token)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await client.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            var wait = resp.Headers.RetryAfter?.Delta ?? resp.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(15);
            if (wait < TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            if (wait > TimeSpan.FromHours(24)) wait = TimeSpan.FromHours(24);
            _cache.Store(BrapiPauseKey(authorized), true, wait);
        }
        return resp;
    }

    /// The index is a fallback here, and the provider refreshes it at most every few minutes:
    /// one answer, or one failure, serves the whole interval.
    private async Task<LiveQuoteEntry?> BrapiIndexQuoteAsync(string symbol, CancellationToken ct)
    {
        var key = "brapi:ifix:quote:" + symbol;
        if (_cache.TryGetValue(key, out LiveQuoteEntry? saved)) return saved;
        LiveQuoteEntry? entry = null;
        using var doc = await FetchBrapiIndexQuoteAsync("IFIX", ct);
        if (doc is not null && GetNullableDouble(doc.RootElement, "regularMarketPrice") is >= 500 and var price)
        {
            var chg = GetNullableDouble(doc.RootElement, "regularMarketChangePercent");
            entry = Stamp(new LiveQuoteEntry(symbol, Math.Round(price, 4), chg is not null ? Math.Round(chg.Value, 2) : null,
                "BRL", "brapi", DateTimeOffset.UtcNow.ToString("O")), doc.RootElement) with
            { Sparkline = QuoteSparkline(doc.RootElement) };
        }
        _cache.Store(key, entry, BrapiIndexTtl);
        return entry;
    }

    private async Task<JsonDocument?> FetchBrapiIndexQuoteAsync(string index, CancellationToken ct)
    {
        var url = $"https://brapi.dev/api/quote/{Uri.EscapeDataString(index)}";
        try
        {
            using var resp = await SendBrapiAsync(url, true, ct);
            if (resp is not { IsSuccessStatusCode: true }) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var resArr) ||
                resArr.ValueKind != JsonValueKind.Array ||
                resArr.GetArrayLength() == 0)
                return null;
            return JsonDocument.Parse(resArr[0].GetRawText());
        }
        catch
        {
            return null;
        }
    }

    private async Task<CandleResponsePayload?> FetchBrapiIndexCandlesAsync(
        string symbol,
        string range,
        string interval,
        CancellationToken ct)
    {
        var historyInterval = IntradayIntervals.Contains(interval) ? "1d" : interval;
        var url = $"https://brapi.dev/api/quote/IFIX?range={Uri.EscapeDataString(range)}&interval={Uri.EscapeDataString(historyInterval)}";
        try
        {
            using var resp = await SendBrapiAsync(url, true, ct);
            if (resp is not { IsSuccessStatusCode: true }) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var resArr) ||
                resArr.ValueKind != JsonValueKind.Array ||
                resArr.GetArrayLength() == 0)
                return null;

            var result = resArr[0];
            if (!result.TryGetProperty("historicalDataPrice", out var hist) ||
                hist.ValueKind != JsonValueKind.Array)
                return null;

            var dedup = new SortedDictionary<long, CandleBar>();
            foreach (var row in hist.EnumerateArray())
            {
                var close = GetNullableDouble(row, "close") ?? GetNullableDouble(row, "adjustedClose");
                if (close is not >= 500) continue;
                if (!row.TryGetProperty("date", out var dateEl) || dateEl.ValueKind != JsonValueKind.Number)
                    continue;
                var ts = dateEl.GetInt64();
                var open = GetNullableDouble(row, "open") ?? close;
                var high = GetNullableDouble(row, "high") ?? Math.Max(open.Value, close.Value);
                var low = GetNullableDouble(row, "low") ?? Math.Min(open.Value, close.Value);
                var volume = GetNullableDouble(row, "volume");
                dedup[ts] = new CandleBar(
                    ts,
                    Math.Round(open.Value, 4),
                    Math.Round(high, 4),
                    Math.Round(low, 4),
                    Math.Round(close.Value, 4),
                    volume is >= 0 ? (long)Math.Round(volume.Value) : 0L);
            }

            if (dedup.Count == 0) return null;
            var bars = dedup.Values.ToList();

            double? regularMarketPrice = GetNullableDouble(result, "regularMarketPrice") is >= 500 and var rmp
                ? Math.Round(rmp, 4)
                : null;
            var previousClose = GetNullableDouble(result, "regularMarketPreviousClose");
            double? changePct = Change(regularMarketPrice, previousClose);

            return Stamp(new CandleResponsePayload(
                symbol,
                "IFIX",
                GetString(result, "longName") ?? GetString(result, "shortName") ?? "IFIX",
                "B3",
                "BRL",
                regularMarketPrice,
                previousClose,
                changePct,
                GetNullableDouble(result, "regularMarketDayHigh"),
                GetNullableDouble(result, "regularMarketDayLow"),
                range,
                historyInterval,
                false,
                bars,
                DateTimeOffset.UtcNow.ToString("O")), result, "brapi");
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument?> FetchBrapiDetailedQuoteAsync(string ticker, CancellationToken ct)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        var token = _brapiToken();
        if (string.IsNullOrWhiteSpace(token) && !FreeBrapiTickers.Contains(clean)) return null;
        if (!IsBrazilianExchangeTicker(clean)) return null;

        (bool Fundamental, bool Dividends, string? Modules)[] shapes = !string.IsNullOrWhiteSpace(token)
            ?
            [
                (true, true, "summaryProfile,defaultKeyStatistics,financialData"),
                (true, true, null),
                (false, false, null)
            ]
            : [(true, true, null)];

        // The plan decides which shape is accepted, not the ticker: learn it once and reuse it.
        var first = _cache.TryGetValue(BrapiTierKey, out int known) ? Math.Min(known, shapes.Length - 1) : 0;
        for (var tier = first; tier < shapes.Length; tier++)
        {
            var cfg = shapes[tier];
            var qs = new List<string>();
            if (cfg.Fundamental) qs.Add("fundamental=true");
            if (cfg.Dividends) qs.Add("dividends=true");
            if (!string.IsNullOrWhiteSpace(cfg.Modules)) qs.Add($"modules={Uri.EscapeDataString(cfg.Modules)}");

            var url = $"https://brapi.dev/api/quote/{Uri.EscapeDataString(clean)}" + (qs.Count > 0 ? "?" + string.Join('&', qs) : "");
            try
            {
                using var resp = await SendBrapiAsync(url, true, ct);
                if (resp is null) return null;
                if (!resp.IsSuccessStatusCode)
                {
                    // Only a refusal of the request itself says the plan lacks this shape.
                    if ((int)resp.StatusCode is 400 or 402 or 403) continue;
                    return null;
                }
                _cache.Store(BrapiTierKey, tier, TimeSpan.FromHours(24));
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("results", out var resArr) &&
                    resArr.ValueKind == JsonValueKind.Array && resArr.GetArrayLength() > 0)
                {
                    return JsonDocument.Parse(resArr[0].GetRawText());
                }
                return null;
            }
            catch
            {
                // A failed attempt is not evidence about the plan: do not spend another request on it.
                return null;
            }
        }
        return null;
    }
}
