using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class MarketProxyService
{
    private sealed record SourcePage(List<SearchResultItem> Items, int Raw, int? Total, int Unknown, bool More,
        string Signature, string[] Sectors);
    private sealed class CatalogRun
    {
        public readonly string Revision = Guid.NewGuid().ToString("N");
        public readonly DateTimeOffset Start = DateTimeOffset.UtcNow;
        public readonly SemaphoreSlim Gate = new(1);
        public readonly Dictionary<int, SourcePage> Pages = [];
        public readonly HashSet<string> Seen = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<int, string> Tokens = [];
        public int? Total;
        public int Read;
        public int Unknown;
        public bool Complete;
    }
    private readonly MemoryCache _catalogCache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly Func<string?> _catalogMode;
    private readonly object _catalogLock = new();

    private static (string Class, string Quote)? CatalogKind(string symbol, string? type, string? sub, string name)
    {
        var subtype = sub?.Trim().ToLowerInvariant();
        var kind = type?.Trim().ToLowerInvariant();
        if (kind is "stock" or "bdr" && (subtype is "etf" or "fii" || KnownB3Etfs.Contains(symbol))) return null;
        if (kind == "bdr") return ("BDRs", "BDR");
        if (kind == "stock") return ("Ações BR", "EQUITY");
        if (kind is not ("fund" or "etf" or "fii")) return null;
        var etf = kind == "etf" || subtype == "etf" || KnownB3Etfs.Contains(symbol) || Regex.IsMatch(name, @"\bETF\b", RegexOptions.IgnoreCase);
        var fii = kind == "fii" || subtype == "fii" || Regex.IsMatch(name, @"\b(FII|FUNDO DE INVESTIMENTO IMOBILI[ÁA]RIO)\b", RegexOptions.IgnoreCase);
        if (etf == fii || subtype is not (null or "" or "fii" or "etf" or "fund")) return null;
        return fii ? ("FIIs", "FII") : ("ETFs", "ETF");
    }

    private async Task<SourcePage> ReadCatalogSource(string market, string? search, string? sector, int size, int page, CancellationToken ct)
    {
        var type = market switch { "fiis" or "etfs" => "fund", "acoes" => "stock", "bdrs" => "bdr", _ => "" };
        var sort = type == "stock" && search == null ? "market_cap_basic" : "volume";
        var url = $"https://brapi.dev/api/quote/list?sortBy={sort}&sortOrder=desc&limit={size}&page={page}";
        if (type != "") url += "&type=" + type;
        if (search != null) url += "&search=" + Uri.EscapeDataString(search);
        if (sector != null) url += "&sector=" + Uri.EscapeDataString(sector);
        var token = GetBrapiToken();
        if (!string.IsNullOrWhiteSpace(token)) url += "&token=" + Uri.EscapeDataString(token);
        using var response = await _httpClientFactory.CreateClient("MarketUpstream").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;
        int? Number(string field) => root.TryGetProperty(field, out var n) && n.TryGetInt32(out var value) ? value : null;
        if ((Number("currentPage") ?? Number("page")) is int actual && actual != page) throw new InvalidDataException();
        if (!root.TryGetProperty("stocks", out var stocks) || stocks.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        var raw = stocks.GetArrayLength();
        var total = Number("totalCount");
        if (raw > size || total < 0) throw new InvalidDataException();
        bool? more = root.TryGetProperty("hasNextPage", out var next) ? next.GetBoolean() :
            Number("totalPages") is int pages ? page < pages : total.HasValue ? (long)size * page < total : null;
        if (more == null || total == null && raw == 0 && more == false && page == 1) throw new InvalidDataException();
        var now = DateTimeOffset.UtcNow;
        var unknown = 0;
        List<string> symbols = [];
        List<SearchResultItem> items = [];
        foreach (var stock in stocks.EnumerateArray())
        {
            var symbol = GetString(stock, "stock")?.Trim().ToUpperInvariant() ?? "";
            symbols.Add(symbol);
            var name = GetString(stock, "name")?.Trim() ?? symbol;
            var kind = CatalogKind(symbol, GetString(stock, "type") ?? type, GetString(stock, "subType"), name);
            if (!IsSafeSymbol(symbol) || kind == null) { unknown++; continue; }
            if (FractionalB3Regex().IsMatch(symbol)) continue;
            var (cls, quote) = kind.Value;
            if (market != "todos" && cls != (market switch { "fiis" => "FIIs", "etfs" => "ETFs", "bdrs" => "BDRs", _ => "Ações BR" })) continue;
            items.Add(MarketTrace.Attach(new SearchResultItem(symbol, symbol, name, "B3", quote, cls, "BRL",
                GetString(stock, "sector") ?? cls, GetNullableDouble(stock, "close"), GetNullableDouble(stock, "change"),
                GetNullableDouble(stock, "volume"), GetNullableDouble(stock, "market_cap")), "brapi", now));
        }
        var sectors = root.TryGetProperty("availableSectors", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).ToArray() : Array.Empty<string>();
        return new(items.OrderByDescending(i => sort == "volume" ? i.Volume : i.MarketCap).ThenBy(MarketTrace.Key, StringComparer.Ordinal).ToList(),
            raw, total, unknown, more.Value, string.Join("|", symbols.Order(StringComparer.Ordinal)), sectors);
    }

    private async Task<object> CatalogWindow(string market, string? search, string? sector, int size, int page, string? cursor, CancellationToken ct)
    {
        var key = ("catalog16", market, search, sector, size);
        CatalogRun run;
        lock (_catalogLock)
        {
            if (_catalogMode() == "last" && _catalogCache.TryGetValue(("catalog16-last", market, search, sector, size), out CatalogRun? last) && last != null)
                run = last;
            else
            {
                if (!_catalogCache.TryGetValue(key, out CatalogRun? found) || found == null)
                {
                    found = new();
                    _catalogCache.Set(key, found, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
                }
                run = found;
            }
        }
        await run.Gate.WaitAsync(ct);
        try
        {
            object Result(string status, SourcePage? source = null, string? nextCursor = null)
            {
                var complete = run.Complete && source != null && status != "partial";
                if (source != null && status == "partial" && !run.Pages.ContainsKey(page))
                    source = source with { Items = source.Items.DistinctBy(MarketTrace.Key).ToList() };
                return new
                {
                    items = source?.Items ?? [],
                    totalCount = complete ? run.Seen.Count : 0,
                    rawTotal = run.Total,
                    eligibleTotal = complete ? (int?)run.Seen.Count : null,
                    unknownCount = run.Unknown,
                    rawRead = run.Read,
                    totalKnown = complete,
                    status,
                    revision = run.Revision,
                    nextCursor,
                    hasMore = nextCursor != null,
                    sectors = source?.Sectors ?? [],
                    brapiTokenConfigured = IsBrapiTokenConfigured,
                    fetchedAt = run.Start.ToString("O")
                };
            }
            if (page > 250) return Result("partial");
            if (cursor != null && (!run.Tokens.TryGetValue(page, out var expected) || cursor != expected))
                return Result("expired");
            if (!run.Pages.TryGetValue(page, out var data))
            {
                if (page != run.Pages.Count + 1 || run.Complete)
                {
                    if (cursor == null && page <= 250)
                    {
                        try { return Result("partial", await ReadCatalogSource(market, search, sector, size, page, ct)); }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or IOException)
                        { return Result("interrupted"); }
                    }
                    return Result("expired");
                }

                try { data = await ReadCatalogSource(market, search, sector, size, page, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or IOException)
                { return Result("interrupted"); }
                var total = run.Total ?? data.Total;
                if (run.Total.HasValue && data.Total != run.Total ||
                   data.Raw > 0 && run.Pages.Values.Any(p => p.Signature == data.Signature) ||
                   total.HasValue && (run.Read + data.Raw > total || !data.More && run.Read + data.Raw != total) ||
                   !data.More && data.Raw == 0 && total == null && page > 1)
                    return Result("interrupted");
                // A contradictory continuation cannot extend this generation. Keep visible rows retryable.
                if (data.More && total == run.Read + data.Raw)
                {
                    data.Items.RemoveAll(i => run.Seen.Contains(MarketTrace.Key(i)));
                    return Result("partial", data);
                }
                data.Items.RemoveAll(i => !run.Seen.Add(MarketTrace.Key(i)));
                run.Pages.Add(page, data);
                run.Total = total;
                run.Read += data.Raw;
                run.Unknown += data.Unknown;
                run.Complete = !data.More;
                if (data.More && page < 250) run.Tokens[page + 1] = Guid.NewGuid().ToString("N");
                if (run.Complete)
                    _catalogCache.Set(("catalog16-last", market, search, sector, size), run, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(1)));
            }
            if (page == 250 && data.More) return Result("partial", data);
            return data.More ? Result("continue", data, run.Tokens[page + 1]) : Result("end", data);
        }
        finally { run.Gate.Release(); }
    }
}
