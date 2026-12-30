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
    public async Task<(List<SearchResultItem> Items, int TotalCount, List<string> Sectors)> FetchBrapiCatalogAsync(
        string? search,
        string? type,
        string? sector,
        int limit,
        int page,
        CancellationToken ct)
    {
        var clampedLimit = Math.Clamp(limit, 1, 60);
        var clampedPage = Math.Clamp(page, 1, 25);
        var cacheKey = $"brapi-cat:{search}|{type}|{sector}|{clampedLimit}|{clampedPage}";
        if (_cache.TryGetValue(cacheKey, out (List<SearchResultItem>, int, List<string>) cached))
        {
            return cached;
        }

        var sortBy = type == "stock" && string.IsNullOrWhiteSpace(search) ? "market_cap_basic" : "volume";
        var qs = new List<string>
        {
            $"sortBy={sortBy}",
            "sortOrder=desc",
            $"limit={clampedLimit}"
        };
        if (clampedPage > 1) qs.Add($"page={clampedPage}");
        if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
        if (!string.IsNullOrWhiteSpace(type)) qs.Add($"type={Uri.EscapeDataString(type)}");
        if (!string.IsNullOrWhiteSpace(sector)) qs.Add($"sector={Uri.EscapeDataString(sector)}");

        var url = $"https://brapi.dev/api/quote/list?{string.Join('&', qs)}";
        try
        {
            // The listing is public: sending the key would only spend the account quota.
            using var resp = await SendBrapiAsync(url, false, ct);
            if (resp is not { IsSuccessStatusCode: true }) return ([], 0, []);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var items = new List<SearchResultItem>();
            if (root.TryGetProperty("stocks", out var stocksEl) && stocksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in stocksEl.EnumerateArray())
                {
                    var sym = (GetString(s, "stock") ?? string.Empty).Trim().ToUpperInvariant();
                    if (string.IsNullOrEmpty(sym) || !IsSafeSymbol(sym) || FractionalB3Regex().IsMatch(sym)) continue;
                    var rawName = (GetString(s, "name") ?? sym).Trim();
                    var closePrice = GetNullableDouble(s, "close");
                    if (string.IsNullOrWhiteSpace(search) &&
                        rawName.Equals(sym, StringComparison.OrdinalIgnoreCase) &&
                        (closePrice is null || closePrice < 2d))
                    {
                        continue;
                    }

                    var bType = GetString(s, "type");
                    var bSub = GetString(s, "subType");
                    var cls = ClassifyMarketTicker(sym, brapiType: bType, brapiSubType: bSub, exchange: "B3");
                    var quoteType = bSub == "etf" ? "ETF" : bType == "fund" ? "FII" : bType == "bdr" ? "BDR" : "EQUITY";

                    items.Add(MarketTrace.Attach(new SearchResultItem(
                        sym,
                        sym,
                        rawName,
                        "B3",
                        quoteType,
                        cls.AssetClass,
                        "BRL",
                        GetString(s, "sector") ?? cls.AssetClass,
                        closePrice,
                        GetNullableDouble(s, "change"),
                        GetNullableDouble(s, "volume"),
                        GetNullableDouble(s, "market_cap")), "brapi", DateTimeOffset.UtcNow));
                }
            }

            var totalCount = root.TryGetProperty("totalCount", out var tcEl) && tcEl.ValueKind == JsonValueKind.Number
                ? tcEl.GetInt32()
                : items.Count;

            var sectors = new List<string>();
            if (root.TryGetProperty("availableSectors", out var secEl) && secEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var se in secEl.EnumerateArray())
                {
                    if (se.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(se.GetString()))
                        sectors.Add(se.GetString()!);
                }
            }

            var tuple = (items, totalCount, sectors);
            _cache.Store(cacheKey, tuple, TimeSpan.FromMinutes(15));
            return tuple;
        }
        catch
        {
            return ([], 0, []);
        }
    }

    private async Task<List<SearchResultItem>> SearchYahooSymbolsAsync(string query, CancellationToken ct)
    {
        var cacheKey = $"ysearch:{query.ToLowerInvariant()}";
        if (_cache.TryGetValue(cacheKey, out List<SearchResultItem>? cached) && cached is not null)
        {
            return cached;
        }

        var allowedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EQUITY", "ETF", "INDEX", "CURRENCY", "CRYPTOCURRENCY", "MUTUALFUND"
        };

        var client = _httpClientFactory.CreateClient("MarketUpstream");
        foreach (var host in YahooHosts)
        {
            try
            {
                var url = $"{host}/v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount=12&newsCount=0&listsCount=0";
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

                var items = new List<SearchResultItem>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (doc.RootElement.TryGetProperty("quotes", out var quotesEl) && quotesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var q in quotesEl.EnumerateArray())
                    {
                        var sym = (GetString(q, "symbol") ?? string.Empty).Trim().ToUpperInvariant();
                        if (string.IsNullOrEmpty(sym) || !IsSafeSymbol(sym) || !seen.Add(sym)) continue;
                        var qt = GetString(q, "quoteType");
                        if (!string.IsNullOrEmpty(qt) && !allowedTypes.Contains(qt)) continue;

                        var displayTicker = sym.EndsWith(".SA", StringComparison.Ordinal)
                            ? sym[..^3]
                            : string.Equals(qt, "CRYPTOCURRENCY", StringComparison.OrdinalIgnoreCase) && sym.EndsWith("-USD", StringComparison.Ordinal)
                                ? sym[..^4]
                                : sym;
                        var exchange = GetString(q, "exchDisp") ?? GetString(q, "exchange") ?? (sym.EndsWith(".SA", StringComparison.Ordinal) ? "B3" : "Global");
                        var cls = ClassifyMarketTicker(sym, quoteType: qt, exchange: exchange);

                        items.Add(MarketTrace.Attach(new SearchResultItem(
                            sym,
                            displayTicker,
                            GetString(q, "longname") ?? GetString(q, "shortname") ?? displayTicker,
                            exchange,
                            qt ?? "EQUITY",
                            cls.AssetClass,
                            cls.Currency,
                            GetString(q, "sector") ?? cls.AssetClass), "yahoo", DateTimeOffset.UtcNow));

                        if (items.Count >= 10) break;
                    }
                }

                _cache.Store(cacheKey, items, TimeSpan.FromSeconds(60));
                return items;
            }
            catch
            {
                // Try next host
            }
        }
        return [];
    }

    public async Task<List<SearchResultItem>> GetUnifiedSearchAsync(string query, string? marketFilter, CancellationToken ct)
    {
        var mf = (marketFilter ?? string.Empty).Trim().ToLowerInvariant();
        var wantB3 = string.IsNullOrEmpty(mf) || mf is "todos" or "b3" or "acoes" or "fiis" or "etfs" or "bdrs";
        var wantGlobal = string.IsNullOrEmpty(mf) || mf is "todos" or "eua" or "etfs" or "cripto";
        var brapiType = mf switch { "acoes" => "stock", "fiis" => "fund", "bdrs" => "bdr", _ => "" };

        var stored = Sources.BrapiFirst(MarketData.Catalog);
        var brapiTask = !wantB3 ? Task.FromResult<List<SearchResultItem>>([])
            : stored ? SearchCatalogAsync(query, mf, ct) : ListedAsync();
        async Task<List<SearchResultItem>> ListedAsync() => (await FetchBrapiCatalogAsync(query, brapiType, null, 12, 1, ct)).Items;
        var yahooTask = wantGlobal
            ? SearchYahooSymbolsAsync(query, ct)
            : Task.FromResult<List<SearchResultItem>>([]);

        await Task.WhenAll(brapiTask, yahooTask);

        var merged = new Dictionary<string, SearchResultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in await brapiTask) merged[MarketTrace.Key(item)] = item;
        foreach (var item in stored ? await AsListedAsync(await yahooTask, ct) : await yahooTask) merged.TryAdd(MarketTrace.Key(item), item);

        var qUpper = query.Trim().ToUpperInvariant();
        foreach (var preset in GlobalDiscoveryPresets)
        {
            if (preset.DisplayTicker.Contains(qUpper, StringComparison.OrdinalIgnoreCase) ||
                preset.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                merged.TryAdd(MarketTrace.Key(preset), MarketTrace.Attach(preset, "preset", DateTimeOffset.UtcNow));
            }
        }

        var list = merged.Values.AsEnumerable();
        list = mf switch
        {
            "acoes" => list.Where(i => i.AssetClass == "Ações BR"),
            "fiis" => list.Where(i => i.AssetClass == "FIIs"),
            "etfs" => list.Where(i => i.AssetClass == "ETFs"),
            "bdrs" => list.Where(i => i.AssetClass == "BDRs"),
            "eua" => list.Where(i => i.AssetClass == "Stocks EUA" || (i.AssetClass == "ETFs" && i.Currency == "USD")),
            "cripto" => list.Where(i => i.AssetClass == "Cripto"),
            _ => list
        };

        return list
            .OrderByDescending(i => i.DisplayTicker.Equals(qUpper, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => i.DisplayTicker.StartsWith(qUpper, StringComparison.OrdinalIgnoreCase))
            .Take(16)
            .ToList();
    }

    public async Task<object> GetCatalogAsync(
        string market,
        string? search,
        string? sector,
        int limit,
        int page,
        CancellationToken ct, string? cursor = null)
    {
        var mf = string.IsNullOrWhiteSpace(market) ? "todos" : market.Trim().ToLowerInvariant();
        var limitNum = Math.Clamp(limit, 1, 60);
        var pageNum = Math.Max(page, 1);

        if (mf is "eua" or "cripto")
        {
            var items = GlobalDiscoveryPresets
                .Where(p => mf == "cripto"
                    ? p.AssetClass == "Cripto"
                    : p.AssetClass == "Stocks EUA" || (p.AssetClass == "ETFs" && p.Currency == "USD"))
                .ToList();

            if (!string.IsNullOrWhiteSpace(search))
            {
                items = items
                    .Where(i => i.DisplayTicker.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                i.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (items.Count < 4)
                {
                    var extras = await GetUnifiedSearchAsync(search, mf, ct);
                    var seen = items.Select(MarketTrace.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var ex in extras)
                    {
                        if (seen.Add(MarketTrace.Key(ex))) items.Add(ex);
                    }
                }
            }

            return new
            {
                items = items.Skip((Math.Min(pageNum, 251) - 1) * limitNum).Take(limitNum).Select(p => p.Trace == null ? MarketTrace.Attach(p, "preset", DateTimeOffset.UtcNow) : p).ToList(),
                totalCount = items.Count,
                totalKnown = false,
                hasMore = (long)pageNum * limitNum < items.Count,
                sectors = items.Select(i => i.Sector).Distinct().ToList(),
                brapiTokenConfigured = IsBrapiTokenConfigured,
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            };
        }

        if (Sources.BrapiFirst(MarketData.Catalog))
            return await StoredCatalogAsync(mf, search, sector, limitNum, pageNum, cursor, ct);
        if (_catalogMode() != "legacy")
            return await CatalogWindow(mf is "fiis" or "etfs" or "acoes" or "bdrs" ? mf : "todos", search, sector, limitNum, pageNum, cursor, ct);
        pageNum = Math.Min(pageNum, 25);
        var brapiType = mf switch
        {
            "acoes" => "stock",
            "fiis" or "etfs" => "fund",
            "bdrs" => "bdr",
            _ => string.IsNullOrWhiteSpace(search) && string.IsNullOrWhiteSpace(sector) && pageNum == 1 ? "stock" : ""
        };

        var (brapiItems, brapiTotal, brapiSectors) = await FetchBrapiCatalogAsync(search, brapiType, sector, limitNum, pageNum, ct);
        var resultItems = brapiItems.ToList();

        if (mf == "fiis")
        {
            resultItems = resultItems.Where(i => i.AssetClass == "FIIs").ToList();
        }
        else if (mf == "etfs")
        {
            resultItems = resultItems.Where(i => i.AssetClass == "ETFs")
                .Concat(GlobalDiscoveryPresets.Where(p => p.AssetClass == "ETFs"))
                .ToList();
        }
        else if (mf == "todos" && pageNum == 1 && string.IsNullOrWhiteSpace(search) && string.IsNullOrWhiteSpace(sector))
        {
            var seen = resultItems.Select(MarketTrace.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var p in GlobalDiscoveryPresets.Take(10))
            {
                if (seen.Add(MarketTrace.Key(p))) resultItems.Add(p);
            }
        }

        var totalCount = brapiTotal > 0 ? brapiTotal : resultItems.Count;
        return new
        {
            items = resultItems.Select(p => p.Trace == null ? MarketTrace.Attach(p, "preset", DateTimeOffset.UtcNow) : p).ToList(),
            totalCount,
            status = "partial",
            totalKnown = false,
            hasMore = pageNum < 25 && pageNum * limitNum < totalCount,
            sectors = brapiSectors,
            brapiTokenConfigured = IsBrapiTokenConfigured,
            fetchedAt = DateTimeOffset.UtcNow.ToString("O")
        };
    }
}
