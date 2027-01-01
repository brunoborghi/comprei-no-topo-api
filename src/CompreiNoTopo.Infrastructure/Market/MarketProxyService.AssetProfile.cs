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
    public async Task<DynamicAssetProfilePayload?> GetDynamicAssetProfileAsync(string ticker, CancellationToken ct)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return null;

        var fieldPolicy = Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS") ?? "";
        var cacheKey = $"profile:{clean}:{fieldPolicy}";
        if (_cache.TryGetValue(cacheKey, out DynamicAssetProfilePayload? cached) && cached is not null)
        {
            return cached;
        }

        if (IsBrazilianExchangeTicker(clean) && Sources.BrapiFirst(MarketData.Profile))
            return await B3ProfileAsync(clean, fieldPolicy, ct) is { } listed ? _cache.Store(cacheKey, listed, _settings.Seconds("market.profileSeconds")) : null;

        var yahooTask = FetchYahooEventsAndMetaAsync(clean, "5y", ct);
        var brapiTask = BrapiProfileAsync(clean, ct);
        var catTask = IsBrazilianExchangeTicker(clean)
            ? FetchBrapiCatalogAsync(clean, null, null, 5, 1, ct)
            : Task.FromResult<(List<SearchResultItem>, int, List<string>)>(([], 0, []));

        await Task.WhenAll(yahooTask, brapiTask, catTask);

        var (brapiDocument, brapiNow, brapiAt) = await brapiTask;
        using var brapiDoc = brapiDocument;
        var brapiEl = brapiDoc?.RootElement;
        var meta = (await yahooTask).Meta;
        var listHit = (await catTask).Item1.FirstOrDefault(i => i.DisplayTicker.Equals(clean, StringComparison.OrdinalIgnoreCase));

        // The stored answer can be a week old: its price only stands when no other source has one.
        var brapiPrice = brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "regularMarketPrice") : null;
        var livePrice = (brapiNow ? brapiPrice : null)
            ?? (meta.HasValue ? GetNullableDouble(meta.Value, "regularMarketPrice") : null)
            ?? listHit?.Price
            ?? ((await yahooTask).Sparkline.Count > 0 ? (await yahooTask).Sparkline[^1] : null);
        var price = livePrice ?? brapiPrice;

        if (price is not > 0) return null;

        var prevClose = (meta.HasValue ? GetNullableDouble(meta.Value, "previousClose") : null)
            ?? (meta.HasValue ? GetNullableDouble(meta.Value, "chartPreviousClose") : null);

        double? changePct = (brapiEl.HasValue && brapiNow ? GetNullableDouble(brapiEl.Value, "regularMarketChangePercent") : null) is { } bChg
            ? Math.Round(bChg, 2)
            : listHit?.ChangePct ?? (prevClose is > 0 && livePrice is not null ? Math.Round(((price.Value - prevClose.Value) / prevClose.Value) * 100d, 2) : null);

        var cls = ClassifyMarketTicker(
            clean,
            quoteType: (meta.HasValue ? GetString(meta.Value, "instrumentType") : null) ?? listHit?.QuoteType,
            exchange: (meta.HasValue ? GetString(meta.Value, "exchangeName") : null) ?? listHit?.Exchange);

        var events = await ProfileEventsAsync(clean, ct);
        var (dy12m, annualDps5y) = Distributions(events, price.Value);

        JsonElement? keyStats = brapiEl.HasValue && brapiEl.Value.TryGetProperty("defaultKeyStatistics", out var ks) ? ks : null;
        JsonElement? finData = brapiEl.HasValue && brapiEl.Value.TryGetProperty("financialData", out var fd) ? fd : null;
        JsonElement? summaryProfile = brapiEl.HasValue && brapiEl.Value.TryGetProperty("summaryProfile", out var sp) ? sp : null;

        var pl = brapiEl.HasValue && GetNullableDouble(brapiEl.Value, "priceEarnings") is { } plv ? Math.Round(plv, 2) : (double?)null;
        var lpa = brapiEl.HasValue && GetNullableDouble(brapiEl.Value, "earningsPerShare") is { } lpav ? Math.Round(lpav, 2) : (double?)null;
        var pvp = keyStats.HasValue && GetNullableDouble(keyStats.Value, "priceToBook") is > 0 and var pvpv ? Math.Round(pvpv, 2) : (double?)null;
        var vpa = keyStats.HasValue && GetNullableDouble(keyStats.Value, "bookValue") is > 0 and var vpav ? Math.Round(vpav, 2) : (double?)null;
        var roePct = finData.HasValue && GetNullableDouble(finData.Value, "returnOnEquity") is { } roev ? Math.Round(roev * 100d, 2) : (double?)null;

        var brapiCap = brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "marketCap") : null;
        var mcapRaw = (brapiNow ? brapiCap : null) ?? listHit?.MarketCap ?? brapiCap;
        var valorMercadoBi = mcapRaw is > 0 ? Math.Round(mcapRaw.Value / 1e9, 2) : (double?)null;

        var volRaw = (brapiEl.HasValue && brapiNow ? GetNullableDouble(brapiEl.Value, "regularMarketVolume") : null)
            ?? (meta.HasValue ? GetNullableDouble(meta.Value, "regularMarketVolume") : null)
            ?? listHit?.Volume;
        var assetClass = listHit?.AssetClass ?? cls.AssetClass;
        var company = assetClass is "Ações BR" or "Stocks EUA";
        var disabled = fieldPolicy.Split(',', StringSplitOptions.TrimEntries);
        double? Field(string key, double? value) => disabled.Contains(key, StringComparer.OrdinalIgnoreCase) ? null : value;
        dy12m = Field("dy12m", dy12m);

        var name = (brapiEl.HasValue ? GetString(brapiEl.Value, "longName") ?? GetString(brapiEl.Value, "shortName") : null)
            ?? (meta.HasValue ? GetString(meta.Value, "longName") ?? GetString(meta.Value, "shortName") : null)
            ?? listHit?.Name
            ?? clean;

        var sector = (summaryProfile.HasValue ? GetString(summaryProfile.Value, "sector") : null)
            ?? listHit?.Sector
            ?? cls.AssetClass;

        var exchange = (meta.HasValue ? GetString(meta.Value, "fullExchangeName") ?? GetString(meta.Value, "exchangeName") : null)
            ?? listHit?.Exchange
            ?? (cls.Currency == "BRL" ? "B3" : "Global");

        var spark = (await yahooTask).Sparkline.Count >= 2
            ? (await yahooTask).Sparkline
            : [];

        var profile = new DynamicAssetProfilePayload(
            clean,
            name,
            listHit?.AssetClass ?? cls.AssetClass,
            sector,
            exchange,
            cls.Currency,
            Math.Round(price.Value, 2),
            changePct,
            spark,
            meta.HasValue && GetNullableDouble(meta.Value, "fiftyTwoWeekHigh") is { } h52 ? Math.Round(h52, 2) : null,
            meta.HasValue && GetNullableDouble(meta.Value, "fiftyTwoWeekLow") is { } l52 ? Math.Round(l52, 2) : null,
            dy12m,
            annualDps5y,
            new DynamicAssetFundamentals(company ? Field("pl", pl) : null,
                company || assetClass == "FIIs" ? Field("pvp", pvp) : null, company ? Field("lpa", lpa) : null,
                company || assetClass == "FIIs" ? Field("vpa", vpa) : null, valorMercadoBi, null,
                company ? Field("roePct", roePct) : null, dy12m)
            { SessionVolumeUnits = Field("sessionVolumeUnits", volRaw) },
            events,
            brapiEl.HasValue ? "hybrid" : "yahoo",
            brapiEl.HasValue,
            livePrice is null && brapiAt is not null ? brapiAt : DateTimeOffset.UtcNow.ToString("O"));

        _cache.Store(cacheKey, profile, _settings.Seconds("market.profileSeconds"));
        return profile;
    }

    /// Five years of events. A month more is read, because the total and its installments may fall on each side of the first day.
    private async Task<List<ServerCorporateEvent>> ProfileEventsAsync(string clean, CancellationToken ct) =>
        Within(Settled(await GetCorporateEventsAsync(clean, "61mo", ct)), "5y");

    /// The last year and what is still to come, in the same way.
    internal async Task<List<ServerCorporateEvent>> CalendarEventsAsync(string ticker, CancellationToken ct) =>
        Within(Settled(await GetCorporateEventsAsync(ticker, "13mo", ct)), "1y");

    /// The events with each distribution once. The stored history keeps the total of the feed beside the installments of the
    /// other sources, because no single one of them has its amount: whoever adds them up takes out what is already there.
    /// The events shown and the amounts of the year come from this same list, and have to agree.
    private static List<ServerCorporateEvent> Settled(List<ServerCorporateEvent> events)
    {
        var cash = new List<HistoricalDividendEvent>();
        for (var i = 0; i < events.Count; i++)
            if (TryMapCashEvent(events[i]) is { } mapped)
                cash.Add(mapped with { EventId = i.ToString(CultureInfo.InvariantCulture), RecordDate = events[i].RecordDate });
        var left = CorporateDividendCanonicalizer.WithoutSettled(cash).ToDictionary(e => e.EventId!, e => e.AmountPerShare);
        var read = cash.Select(e => e.EventId).ToHashSet();
        return [.. events.Select((ev, i) => (Event: ev, Id: i.ToString(CultureInfo.InvariantCulture)))
            .Where(x => !read.Contains(x.Id) || left.ContainsKey(x.Id))
            .Select(x => left.TryGetValue(x.Id, out var amount) && amount != x.Event.AmountPerShare
                ? x.Event with { AmountPerShare = Math.Round(amount, 6) } : x.Event)];
    }

    /// What was paid per share in the last twelve months over the price, and in each of the last five years.
    private static (double? Dy12m, List<double> Annual) Distributions(IEnumerable<ServerCorporateEvent> events, double price)
    {
        var now = DateTimeOffset.UtcNow;
        var oneYearAgo = now.AddDays(-365);
        double div12mSum = 0;
        var byYear = new Dictionary<int, double>();

        foreach (var ev in events)
        {
            if (ev.Kind is "dividend" or "jcp" && ev.AmountPerShare is > 0 &&
                DateTimeOffset.TryParseExact(ev.ExDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                if (dt >= oneYearAgo && dt <= now) div12mSum += ev.AmountPerShare.Value;
                if (dt.Year >= 2020)
                {
                    byYear[dt.Year] = byYear.GetValueOrDefault(dt.Year) + ev.AmountPerShare.Value;
                }
            }
        }

        var cy = DateTime.UtcNow.Year;
        var annualDps5y = Enumerable.Range(cy - 4, 5)
            .Select(y => Math.Round(byYear.GetValueOrDefault(y), 4))
            .ToList();
        return (div12mSum > 0 ? Math.Round((div12mSum / price) * 100d, 2) : null, annualDps5y);
    }

    private static bool TryGetChartResult0(JsonElement root, out JsonElement res0)
    {
        res0 = default;
        if (root.TryGetProperty("chart", out var chart) &&
            chart.TryGetProperty("result", out var results) &&
            results.ValueKind == JsonValueKind.Array &&
            results.GetArrayLength() > 0)
        {
            res0 = results[0];
            return true;
        }
        return false;
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        return el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static double? GetNullableDouble(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d))
            return d;
        return null;
    }

    private static List<double?> ReadDoubleArray(JsonElement el, string prop)
    {
        var list = new List<double?>();
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var d) && double.IsFinite(d))
                list.Add(d);
            else
                list.Add(null);
        }
        return list;
    }
}
