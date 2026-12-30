using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

// The profile of an asset of B3: the facts of the company from brapi, the price, the bars and the events from their own readers.
public sealed partial class MarketProxyService
{
    private static readonly TimeSpan CompanyAge = TimeSpan.FromHours(24), CompanyRetry = TimeSpan.FromHours(1);

    private static bool CompanyCurrent(SourceCollection state)
    {
        static bool Within(string? instant, TimeSpan age) => DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) && DateTimeOffset.UtcNow - at < age;
        return Within(state.AnsweredAt, CompanyAge) || Within(state.FailedAt, CompanyRetry);
    }

    /// Three requests at most, and one answer kept for a day under the source of the older profile, in the shape
    /// that one had: going back to it by the setting reads this answer too. Null when nothing is known. Never throws.
    private async Task<JsonDocument?> CompanyAsync(string clean, CancellationToken ct)
    {
        var key = "brapi:company:" + clean;
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SourceCollection? saved = null;
        try
        {
            if (!_cache.TryGetValue(key, out saved) || saved is null)
            {
                while (!_brapiTurns.TryAdd(key, turn))
                    if (_brapiTurns.TryGetValue(key, out var other)) await other.Task.WaitAsync(ct);
                try
                {
                    if (!_cache.TryGetValue(key, out saved) || saved is null) saved = await CollectCompanyAsync(clean, key, ct);
                }
                finally
                {
                    _brapiTurns.TryRemove(key, out _);
                    turn.SetResult();
                }
            }
            return saved.Answer is null ? null : JsonDocument.Parse(saved.Answer);
        }
        catch (Exception ex) when (ex is JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<SourceCollection> CollectCompanyAsync(string clean, string key, CancellationToken ct)
    {
        var state = new SourceCollection();
        if (_sharedMarketRepository is not null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            state = (await _sharedMarketRepository.GetCorporateEventsCacheDocumentAsync(clean, limit.Token))?.Sources?.GetValueOrDefault(BrapiProfileSource) ?? state;
        }
        ct.ThrowIfCancellationRequested();
        if (CompanyCurrent(state)) return _cache.Store(key, state, CompanyRetry);
        if (!IsBrapiTokenConfigured || _brapi.Budget.Closed(BrapiUse.Profile)) return _cache.Store(key, state, TimeSpan.FromMinutes(5));

        var profile = _brapi.ProfilesAsync([clean], ct);
        var statistics = _brapi.StatisticsAsync([clean], ct);
        var financial = _brapi.FinancialDataAsync([clean], ct);
        await Task.WhenAll(profile, statistics, financial);
        T? Of<T>(BrapiBatch<BrapiRow<T>> batch) where T : class =>
            batch.Rows.FirstOrDefault(r => BrapiSymbols.Canonical(r.RequestedSymbol) == clean)?.Data;

        var kept = Previous(state.Answer);
        var (p, s, f) = (await profile, await statistics, await financial);
        // A part that did not come keeps what was known. A part that came without a field takes the old value away.
        if (p.Failed.Count == 0)
        {
            var data = Of(p);
            kept["longName"] = data?.Name;
            kept["summaryProfile"] = new JsonObject { ["sector"] = data?.B3Classification?.Sector ?? data?.Sector };
        }
        if (s.Failed.Count == 0)
        {
            var data = Of(s);
            kept["priceEarnings"] = data?.TrailingPE;
            kept["earningsPerShare"] = data?.EarningsPerShare;
            kept["marketCap"] = data?.MarketCap;
            kept["dividendYield"] = data?.DividendYield;
            kept["defaultKeyStatistics"] = new JsonObject { ["priceToBook"] = data?.PriceToBook, ["bookValue"] = data?.BookValue };
        }
        if (f.Failed.Count == 0) kept["financialData"] = new JsonObject { ["returnOnEquity"] = Of(f)?.ReturnOnEquity };

        var failed = p.Failed.Count + s.Failed.Count + f.Failed.Count;
        var now = DateTimeOffset.UtcNow.ToString("O");
        // A refusal of our own, or the pause after a 429, is not a failure of the source: it is asked again when it opens.
        var refused = failed > 0 && _brapi.Budget.Closed(BrapiUse.Profile);
        if (failed == 3 && refused) return _cache.Store(key, state, TimeSpan.FromMinutes(5));
        var fresh = new SourceCollection(failed == 0 ? now : null, failed > 0 && !refused ? now : null, failed == 3 ? null : kept.ToJsonString());
        if (_sharedMarketRepository is not null)
            await _sharedMarketRepository.SaveCorporateEventSourcesAsync(clean, new Dictionary<string, SourceCollection> { [BrapiProfileSource] = fresh },
                null, CancellationToken.None);
        return _cache.Store(key, new SourceCollection(fresh.AnsweredAt ?? state.AnsweredAt, fresh.FailedAt, fresh.Answer ?? state.Answer),
            refused ? TimeSpan.FromMinutes(5) : CompanyRetry);
    }

    private static JsonObject Previous(string? answer)
    {
        try
        {
            var kept = answer is null ? null : JsonNode.Parse(answer) as JsonObject;
            // An answer of the older route also had the price of its day.
            foreach (var name in new[] { "regularMarketPrice", "regularMarketChangePercent", "regularMarketVolume", "shortName" }) kept?.Remove(name);
            return kept ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// The last close of each week, as the profile always drew it.
    private static List<double> WeeklyCloses(IEnumerable<CandleBar> bars) =>
        [.. bars.Where(b => b.Close > 0).GroupBy(b => (b.Time / 86400 + 3) / 7).OrderBy(w => w.Key)
            .Select(w => Math.Round(w.MaxBy(b => b.Time)!.Close, 2)).TakeLast(12)];

    private async Task<DynamicAssetProfilePayload?> B3ProfileAsync(string clean, string fieldPolicy, CancellationToken ct)
    {
        var catalog = await _tickers.ReadAsync(ct);
        var row = catalog?.Find(clean);
        var today = catalog is not null && _tickers.IsToday(catalog);
        var assetClass = ListedKind(row?.SubType)?.Class ?? ClassifyMarketTicker(clean, exchange: "B3").AssetClass;
        var company = assetClass == "Ações BR";

        // The provider has these facts of companies only: of a fund or a BDR it has no profile and no statistics.
        var factsTask = company ? CompanyAsync(clean, ct) : Task.FromResult<JsonDocument?>(null);
        var quoteTask = GetQuotesAsync([clean], ct);
        var barsTask = GetCandlesAsync(clean, "1y", "1d", ct);
        var eventsTask = GetCorporateEventsAsync(clean, "5y", ct);
        await Task.WhenAll(factsTask, quoteTask, barsTask, eventsTask);
        using var facts = await factsTask;
        var quote = (await quoteTask).GetValueOrDefault(clean);
        var series = await barsTask;
        List<CandleBar> bars = series?.Bars ?? [];
        var events = await eventsTask;

        // The weekly chart of five years is only asked when there is no daily series.
        var (_, reserve, weekly) = bars.Count > 0 ? ([], null, []) : await FetchYahooEventsAndMetaAsync(clean, "5y", ct);
        var meta = reserve ?? default;
        var last = bars.LastOrDefault(b => b.Close > 0);
        var (price, at) = quote is { Price: > 0 } ? (quote.Price, quote.UpdatedAt)
            : last is not null ? (last.Close, DateTimeOffset.FromUnixTimeSeconds(last.Time).ToString("O"))
            : GetNullableDouble(meta, "regularMarketPrice") is > 0 and var charted ? (charted, DateTimeOffset.UtcNow.ToString("O"))
            : row?.Price is > 0 and var listed ? (listed, catalog!.CollectedAt.ToString("O")) : (0, "");
        if (price <= 0) return null;

        var root = facts?.RootElement ?? default;
        JsonElement Part(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var part) ? part : default;
        var disabled = fieldPolicy.Split(',', StringSplitOptions.TrimEntries);
        double? Field(string key, double? value) => disabled.Contains(key, StringComparer.OrdinalIgnoreCase) ||
            OfficialIndicators.Restricted(clean, key) || value is null ? null : Math.Round(value.Value, 2);
        double? Positive(JsonElement part, string name) => GetNullableDouble(part, name) is > 0 and var value ? value : null;

        var (paid12m, annual) = Distributions(events, price);
        var dy12m = Field("dy12m", paid12m);
        var statistics = Part("defaultKeyStatistics");
        var yield = disabled.Contains("dy12m", StringComparer.OrdinalIgnoreCase) ? null : Field("dividendYieldPct", GetNullableDouble(root, "dividendYield") * 100d) ?? dy12m;
        var cap = Positive(root, "marketCap") ?? (row?.MarketCap is > 0 and var known ? known : null);
        double? High(IEnumerable<double> values) => values.Where(v => v > 0).Select(v => (double?)Math.Round(v, 2)).Max();
        double? Low(IEnumerable<double> values) => values.Where(v => v > 0).Select(v => (double?)Math.Round(v, 2)).Min();
        var spark = bars.Count > 0 ? WeeklyCloses(bars) : weekly;
        // Only the sources that gave something: the facts, the quote and the bars.
        var brapi = facts is not null || quote?.Source == BrapiSource || series?.Clock?.Source == BrapiSource;
        var yahoo = quote?.Source == "yahoo" || series?.Clock?.Source == "yahoo" || reserve is not null;

        return new(clean,
            GetString(root, "longName") ?? row?.Name ?? series?.Name ?? GetString(meta, "longName") ?? GetString(meta, "shortName") ?? clean,
            assetClass,
            GetString(Part("summaryProfile"), "sector") ?? row?.Sector ?? assetClass,
            "B3", "BRL", Math.Round(price, 2),
            quote is { Price: > 0 } ? quote.ChangePct : today && last is null && reserve is null ? row?.ChangePct : null,
            spark.Count >= 2 ? spark : [],
            High(bars.Select(b => b.High)) ?? Positive(meta, "fiftyTwoWeekHigh"),
            Low(bars.Select(b => b.Low)) ?? Positive(meta, "fiftyTwoWeekLow"),
            dy12m, annual,
            new(company ? Field("pl", GetNullableDouble(root, "priceEarnings")) : null,
                company ? Field("pvp", Positive(statistics, "priceToBook")) : null,
                company ? Field("lpa", GetNullableDouble(root, "earningsPerShare")) : null,
                company ? Field("vpa", Positive(statistics, "bookValue")) : null,
                cap is { } value ? Math.Round(value / 1e9, 2) : null, null,
                company ? Field("roePct", GetNullableDouble(Part("financialData"), "returnOnEquity") * 100d) : null, yield)
            { SessionVolumeUnits = Field("sessionVolumeUnits", last?.Volume > 0 ? last.Volume : today ? row?.Volume : null) },
            events, brapi && yahoo ? "hybrid" : brapi || !yahoo ? BrapiSource : "yahoo", facts is not null, at);
    }
}
