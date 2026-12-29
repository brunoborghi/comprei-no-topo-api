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

        // Dividends are never asked here: they have one request a day of their own, below.
        (bool Fundamental, string? Modules)[] shapes = !string.IsNullOrWhiteSpace(token)
            ?
            [
                (true, "summaryProfile,defaultKeyStatistics,financialData"),
                (true, null),
                (false, null)
            ]
            : [(true, null)];

        // The plan decides which shape is accepted, not the ticker: learn it once and reuse it.
        var first = _cache.TryGetValue(BrapiTierKey, out int known) ? Math.Min(known, shapes.Length - 1) : 0;
        for (var tier = first; tier < shapes.Length; tier++)
        {
            var cfg = shapes[tier];
            var qs = new List<string>();
            if (cfg.Fundamental) qs.Add("fundamental=true");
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

    private const string BrapiSource = "brapi";

    /// The free plan gives 1,000 requests in 30 days, about 33 a day. Ten per reconcile leave room for
    /// three full reconciles a day and a tenth of the quota for quotes, profiles and probes.
    private const int DefaultBrapiBudget = 10;

    private int BrapiBudget => int.TryParse(_brapiBudget(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
        ? limit : DefaultBrapiBudget;

    /// What is known about the dividends of one ticker. Asked tells that this read made the request.
    private sealed record BrapiCollection(SourceCollection State, string? Data, bool Asked = false);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _brapiTurns = new(StringComparer.Ordinal);

    private bool BrapiCovers(string clean) =>
        IsBrazilianExchangeTicker(clean) && (IsBrapiTokenConfigured || FreeBrapiTickers.Contains(clean));

    private static bool IsToday(string? instant) =>
        DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) &&
        at.UtcDateTime.Date == DateTime.UtcNow.Date;

    /// One request a day, whatever came of it.
    private static bool BrapiAskedToday(SourceCollection state) => IsToday(state.AnsweredAt) || IsToday(state.FailedAt);

    private BrapiCollection KnownBrapi(string clean, CorporateEventsCacheDocument? stored) =>
        _cache.TryGetValue("brapi:dividends:" + clean, out BrapiCollection? day) && day is not null && BrapiAskedToday(day.State)
            ? day
            : new(stored?.Sources?.GetValueOrDefault(BrapiSource) ?? new(), stored?.BrapiDividends);

    /// The only place that asks the provider for dividends. The answer or the failure of the day is
    /// reused by every reader; the caller persists it when Asked. Never throws.
    private async Task<BrapiCollection> ReadBrapiDividendsAsync(string clean, CorporateEventsCacheDocument? stored, bool mayAsk,
        CancellationToken ct)
    {
        if (!BrapiCovers(clean)) return new(new(), null);
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            while (!_brapiTurns.TryAdd(clean, turn))
                if (_brapiTurns.TryGetValue(clean, out var other)) await other.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return KnownBrapi(clean, stored);
        }
        try
        {
            var known = KnownBrapi(clean, stored);
            if (!mayAsk || BrapiAskedToday(known.State)) return known;
            var (sent, data) = await RequestBrapiDividendsAsync(clean, ct);
            if (!sent) return known;
            var now = DateTimeOffset.UtcNow.ToString("O");
            var day = data is null
                ? known with { State = known.State with { FailedAt = now } }
                : new BrapiCollection(known.State with { AnsweredAt = now }, data);
            _cache.Store("brapi:dividends:" + clean, day, TimeSpan.FromHours(24));
            return day with { Asked = true };
        }
        finally
        {
            _brapiTurns.TryRemove(clean, out _);
            turn.SetResult();
        }
    }

    /// A single shape, never replaced by another: a refusal says nothing about the next ticker.
    private async Task<(bool Sent, string? Data)> RequestBrapiDividendsAsync(string clean, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return (false, null);
        try
        {
            using var resp = await SendBrapiAsync(
                $"https://brapi.dev/api/quote/{Uri.EscapeDataString(clean)}?fundamental=true&dividends=true", true, ct);
            if (resp is null) return (false, null);
            if (!resp.IsSuccessStatusCode) return (true, null);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.TryGetProperty("results", out var results) &&
                results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0
                ? (true, KeptDividends(results[0])) : (true, null);
        }
        catch
        {
            return (true, null);
        }
    }

    /// The raw values of the fields the parser reads, so that a new rule can be applied without a new request.
    private static string KeptDividends(JsonElement result)
    {
        var kept = new Dictionary<string, List<Dictionary<string, JsonElement>>>();
        if (result.TryGetProperty("dividendsData", out var data) && data.ValueKind == JsonValueKind.Object)
            foreach (var list in new[] { "cashDividends", "stockDividends" })
                if (data.TryGetProperty(list, out var rows) && rows.ValueKind == JsonValueKind.Array)
                    kept[list] = rows.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object)
                        .Select(r => r.EnumerateObject()
                            .Where(p => p.Name is "rate" or "factor" or "label" or "lastDatePrior" or "paymentDate")
                            .ToDictionary(p => p.Name, p => p.Value)).ToList();
        return JsonSerializer.Serialize(kept);
    }

    /// The events of today's answer. An older one is already in the stored history, unless that
    /// history has to be rebuilt.
    private static List<ServerCorporateEvent> BrapiEvents(string clean, BrapiCollection collection, bool rebuild = false)
    {
        if (!(rebuild ? collection.State.AnsweredAt != null : IsToday(collection.State.AnsweredAt)) || collection.Data is null) return [];
        try
        {
            using var doc = JsonDocument.Parse(collection.Data);
            return ParseBrapiCashDividends(clean, doc.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private Task SaveBrapiAsync(string clean, BrapiCollection collection, Dictionary<string, SourceCollection> sources)
    {
        if (collection.Asked) sources[BrapiSource] = collection.State;
        // The caller's limit may already be over. The request was spent either way.
        return _sharedMarketRepository is null || sources.Count == 0 ? Task.CompletedTask
            : _sharedMarketRepository.SaveCorporateEventSourcesAsync(clean, sources,
                collection.Asked && IsToday(collection.State.AnsweredAt) ? collection.Data : null, CancellationToken.None);
    }

    /// The tickers that may ask the provider in this reconcile: held first, then the longest without an answer.
    /// The stored documents come along, to be read once.
    private async Task<(HashSet<string> Due, IReadOnlyDictionary<string, CorporateEventsCacheDocument> Stored)> RationBrapiAsync(
        IReadOnlyList<string> tickers, IReadOnlySet<string>? held, CancellationToken ct)
    {
        var stored = new System.Collections.Concurrent.ConcurrentDictionary<string, CorporateEventsCacheDocument>(StringComparer.Ordinal);
        var budget = BrapiBudget;
        if (budget == 0 || BrapiPaused(true)) return ([], stored);
        var open = tickers.Where(t => BrapiCovers(t) && !BrapiAskedToday(KnownBrapi(t, null).State)).ToList();
        if (_sharedMarketRepository is not null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await Parallel.ForEachAsync(open, new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = limit.Token },
                    async (ticker, token) =>
                    {
                        if (await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(ticker, token) is { } document)
                            stored[ticker] = document;
                    });
            }
            catch (Exception)
            {
                // Without the dates there is no order, and a ticker already asked today could be asked again.
                return ([], stored);
            }
        }
        var due = open.Select(t => (Ticker: t, KnownBrapi(t, stored.GetValueOrDefault(t)).State))
            .Where(t => !BrapiAskedToday(t.State))
            .OrderByDescending(t => held?.Contains(t.Ticker) == true)
            .ThenBy(t => t.State.AnsweredAt, StringComparer.Ordinal)
            .ThenByDescending(t => t.State.FailedAt != null)
            .Take(budget).Select(t => t.Ticker).ToHashSet(StringComparer.Ordinal);
        return (due, stored);
    }
}
