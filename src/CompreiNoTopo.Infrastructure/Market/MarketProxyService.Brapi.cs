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
    private async Task<JsonDocument?> FetchBrapiIndexQuoteAsync(string index, CancellationToken ct)
    {
        var token = GetBrapiToken();
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        var qs = string.IsNullOrWhiteSpace(token) ? "" : $"?token={Uri.EscapeDataString(token)}";
        var url = $"https://brapi.dev/api/quote/{Uri.EscapeDataString(index)}{qs}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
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
        var token = GetBrapiToken();
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        var historyInterval = IntradayIntervals.Contains(interval) ? "1d" : interval;
        var qs = new List<string>
        {
            $"range={Uri.EscapeDataString(range)}",
            $"interval={Uri.EscapeDataString(historyInterval)}"
        };
        if (!string.IsNullOrWhiteSpace(token))
            qs.Add($"token={Uri.EscapeDataString(token)}");

        var url = $"https://brapi.dev/api/quote/IFIX?{string.Join('&', qs)}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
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
        var token = GetBrapiToken();
        if (string.IsNullOrWhiteSpace(token) && !FreeBrapiTickers.Contains(clean)) return null;
        if (!IsBrazilianExchangeTicker(clean)) return null;

        var attempts = !string.IsNullOrWhiteSpace(token)
            ? new (bool Fundamental, bool Dividends, string? Modules)[]
            {
                (true, true, "summaryProfile,defaultKeyStatistics,financialData"),
                (true, true, null),
                (false, false, null)
            }
            : new (bool Fundamental, bool Dividends, string? Modules)[]
            {
                (true, true, null)
            };

        var client = _httpClientFactory.CreateClient("MarketUpstream");
        foreach (var cfg in attempts)
        {
            var qs = new List<string>();
            if (cfg.Fundamental) qs.Add("fundamental=true");
            if (cfg.Dividends) qs.Add("dividends=true");
            if (!string.IsNullOrWhiteSpace(cfg.Modules)) qs.Add($"modules={Uri.EscapeDataString(cfg.Modules)}");
            if (!string.IsNullOrWhiteSpace(token)) qs.Add($"token={Uri.EscapeDataString(token)}");

            var url = $"https://brapi.dev/api/quote/{Uri.EscapeDataString(clean)}" + (qs.Count > 0 ? "?" + string.Join('&', qs) : "");
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(token))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("results", out var resArr) &&
                    resArr.ValueKind == JsonValueKind.Array && resArr.GetArrayLength() > 0)
                {
                    return JsonDocument.Parse(resArr[0].GetRawText());
                }
            }
            catch
            {
                // Try fallback tier
            }
        }
        return null;
    }
}
