using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class MarketProxyService : ILiveQuoteProvider
{
    private static readonly string[] YahooHosts =
    [
        "https://query1.finance.yahoo.com",
        "https://query2.finance.yahoo.com"
    ];

    private static readonly HashSet<string> FreeBrapiTickers = new(StringComparer.OrdinalIgnoreCase)
    {
        "PETR4", "VALE3", "ITUB4", "MGLU3"
    };

    private static readonly string[] NonExchangePrefixes =
    [
        "TD-", "TESOURO-", "RDB-", "CDB-", "LCI-", "LCA-", "LFT", "NTN", "LTN", "VGBL", "PGBL", "PREV", "CRI-", "CRA-"
    ];

    private static readonly HashSet<string> CryptoBaseTickers = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTC", "ETH", "SOL", "BNB", "XRP", "ADA", "DOGE", "AVAX", "LINK", "LTC", "DOT", "MATIC", "POL", "TRX", "UNI"
    };

    private static readonly HashSet<string> KnownB3Etfs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOVA11", "IVVB11", "SMAL11", "HASH11", "DIVO11", "IMAB11", "NASD11", "SPXI11", "GOLD11",
        "B5P211", "XFIX11", "FIXA11", "LFTS11", "QBTC11", "QETH11", "WRLD11", "NDIV11", "IRFM11",
        "TECK11", "MATB11", "FIND11", "BRAX11", "PIBB11", "SMALL11", "GOVE11", "ECOO11", "EURP11",
        "XINA11", "ACWI11", "SVAL11", "BOVV11", "BOVB11", "BBSD11", "DEFI11", "WEB311"
    };

    public static readonly HashSet<string> AllowedRanges = new(StringComparer.OrdinalIgnoreCase)
    {
        "1d", "5d", "1mo", "3mo", "6mo", "1y", "2y", "5y", "ytd"
    };

    public static readonly HashSet<string> AllowedEventRanges = new(StringComparer.OrdinalIgnoreCase)
    {
        "1y", "2y", "5y", "10y", "max"
    };

    public static readonly HashSet<string> AllowedIntervals = new(StringComparer.OrdinalIgnoreCase)
    {
        "1m", "2m", "5m", "15m", "30m", "60m", "1h", "1d", "1wk", "1mo"
    };

    private static readonly HashSet<string> IntradayIntervals = new(StringComparer.OrdinalIgnoreCase)
    {
        "1m", "2m", "5m", "15m", "30m", "60m", "1h"
    };

    private static readonly List<SearchResultItem> GlobalDiscoveryPresets =
    [
        new("AAPL", "AAPL", "Apple Inc.", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Tecnologia"),
        new("MSFT", "MSFT", "Microsoft Corporation", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Tecnologia"),
        new("NVDA", "NVDA", "NVIDIA Corporation", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Semicondutores"),
        new("GOOGL", "GOOGL", "Alphabet Inc.", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Tecnologia"),
        new("AMZN", "AMZN", "Amazon.com Inc.", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Consumo & Cloud"),
        new("META", "META", "Meta Platforms Inc.", "NASDAQ", "EQUITY", "Stocks EUA", "USD", "Tecnologia"),
        new("VOO", "VOO", "Vanguard S&P 500 ETF", "NYSE Arca", "ETF", "ETFs", "USD", "Índice S&P 500"),
        new("SCHD", "SCHD", "Schwab US Dividend Equity ETF", "NYSE Arca", "ETF", "ETFs", "USD", "Dividendos EUA"),
        new("QQQ", "QQQ", "Invesco QQQ Trust (Nasdaq-100)", "NASDAQ", "ETF", "ETFs", "USD", "Índice Nasdaq-100"),
        new("O", "O", "Realty Income Corporation", "NYSE", "EQUITY", "Stocks EUA", "USD", "REIT Mensal"),
        new("KO", "KO", "The Coca-Cola Company", "NYSE", "EQUITY", "Stocks EUA", "USD", "Consumo Básico"),
        new("BTC-USD", "BTC", "Bitcoin", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos"),
        new("ETH-USD", "ETH", "Ethereum", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos"),
        new("SOL-USD", "SOL", "Solana", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos"),
        new("BNB-USD", "BNB", "BNB", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos"),
        new("XRP-USD", "XRP", "XRP", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos"),
        new("LINK-USD", "LINK", "Chainlink", "Crypto", "CRYPTOCURRENCY", "Cripto", "USD", "Criptoativos")
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ISharedMarketRepository? _sharedMarketRepository;
    private readonly B3OfficialMarketDataService? _b3OfficialService;

    public MarketProxyService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ISharedMarketRepository? sharedMarketRepository = null,
        B3OfficialMarketDataService? b3OfficialService = null, Func<string?>? catalogMode = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _sharedMarketRepository = sharedMarketRepository;
        _b3OfficialService = b3OfficialService;
        _catalogMode = catalogMode ?? (() => Environment.GetEnvironmentVariable("MARKET_CATALOG_MODE"));
    }

    public bool IsBrapiTokenConfigured => !string.IsNullOrWhiteSpace(GetBrapiToken());

    public static string? GetBrapiToken()
    {
        var token = Environment.GetEnvironmentVariable("BRAPI_TOKEN")?.Trim();
        return string.IsNullOrWhiteSpace(token) || token == "MY_BRAPI_TOKEN" ? null : token;
    }

    [GeneratedRegex(@"^[\^A-Z0-9.=_-]{1,16}$", RegexOptions.Compiled)]
    private static partial Regex SafeSymbolRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}(3|4|5|6|7|8|11|12|13|31|32|33|34|35|39)$", RegexOptions.Compiled)]
    private static partial Regex B3TickerRegex();

    [GeneratedRegex(@"^[A-Z]{4}(32|33|34|35|39)$", RegexOptions.Compiled)]
    private static partial Regex BdrTickerRegex();

    [GeneratedRegex(@"^[A-Z]{4}11$", RegexOptions.Compiled)]
    private static partial Regex FiiOrEtf11Regex();

    [GeneratedRegex(@"^[A-Z]{4}\d{1,2}F$", RegexOptions.Compiled)]
    private static partial Regex FractionalB3Regex();

    public static bool IsSafeSymbol(string? symbol) =>
        !string.IsNullOrWhiteSpace(symbol) &&
        !symbol.Contains("..", StringComparison.Ordinal) &&
        SafeSymbolRegex().IsMatch(symbol.Trim().ToUpperInvariant());

    public static bool IsNonExchangeTicker(string ticker) =>
        NonExchangePrefixes.Any(p => ticker.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static bool IsBrazilianExchangeTicker(string ticker) =>
        B3TickerRegex().IsMatch(ticker.Trim().ToUpperInvariant());

    public static (string AssetClass, string Currency) ClassifyMarketTicker(
        string ticker,
        string? brapiType = null,
        string? brapiSubType = null,
        string? quoteType = null,
        string? exchange = null)
    {
        var upper = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        var baseCrypto = upper.EndsWith("-USD", StringComparison.Ordinal) || upper.EndsWith("-BRL", StringComparison.Ordinal)
            ? upper[..^4]
            : upper;

        if (string.Equals(quoteType, "CRYPTOCURRENCY", StringComparison.OrdinalIgnoreCase) ||
            upper.EndsWith("-USD", StringComparison.Ordinal) ||
            upper.EndsWith("-BRL", StringComparison.Ordinal) ||
            CryptoBaseTickers.Contains(baseCrypto))
        {
            return ("Cripto", upper.EndsWith("-BRL", StringComparison.Ordinal) ? "BRL" : "USD");
        }

        if (string.Equals(brapiType, "bdr", StringComparison.OrdinalIgnoreCase) || BdrTickerRegex().IsMatch(upper))
            return ("BDRs", "BRL");

        if (KnownB3Etfs.Contains(upper) || string.Equals(brapiSubType, "etf", StringComparison.OrdinalIgnoreCase))
            return ("ETFs", "BRL");

        if (string.Equals(brapiType, "fund", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(brapiSubType, "fii", StringComparison.OrdinalIgnoreCase) ||
            (FiiOrEtf11Regex().IsMatch(upper) && !KnownB3Etfs.Contains(upper)))
            return ("FIIs", "BRL");

        if (IsBrazilianExchangeTicker(upper) ||
            string.Equals(exchange, "B3", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exchange, "SAO", StringComparison.OrdinalIgnoreCase))
            return ("Ações BR", "BRL");

        if (string.Equals(quoteType, "ETF", StringComparison.OrdinalIgnoreCase))
            return ("ETFs", "USD");

        return ("Stocks EUA", "USD");
    }

    public static string[] ToYahooCandidates(string inputSymbol)
    {
        var upper = inputSymbol.Trim().ToUpperInvariant();
        if (upper is "IFIX" or "^IFIX" or "IFIX.SA") return ["IFIX.SA", "IFIX"];
        if (CryptoBaseTickers.Contains(upper)) return [$"{upper}-USD", upper];
        if (upper.Contains('.') || upper.StartsWith('^') || upper.Contains('=') || upper.Contains('-')) return [upper];
        if (IsBrazilianExchangeTicker(upper)) return [$"{upper}.SA", upper];
        return [upper, $"{upper}.SA"];
    }

    private async Task<JsonDocument?> FetchYahooChartAsync(
        string yahooSymbol,
        string range,
        string interval,
        bool includeEvents,
        CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("MarketUpstream");
        var encoded = Uri.EscapeDataString(yahooSymbol);
        var eventsQs = includeEvents ? "&events=div%2Csplit" : string.Empty;

        foreach (var host in YahooHosts)
        {
            try
            {
                var url =
                    $"{host}/v8/finance/chart/{encoded}?interval={Uri.EscapeDataString(interval)}" +
                    $"&range={Uri.EscapeDataString(range)}&includePrePost=false{eventsQs}";
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            }
            catch
            {
                // Try next Yahoo host
            }
        }
        return null;
    }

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
                    _cache.Set(cacheKey, entry, TimeSpan.FromSeconds(12));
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
                _cache.Set(cacheKey, entry, TimeSpan.FromSeconds(12));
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
                    _cache.Set(cacheKey, entry, TimeSpan.FromSeconds(12));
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

    public async Task<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>> RestoreDailyClosesAsync(
        IReadOnlyList<string> symbols, CancellationToken ct)
    {
        var saved = new Dictionary<string,IReadOnlyDictionary<DateOnly,double>>();
        foreach (var symbol in symbols)
            if (_cache.Get<IReadOnlyDictionary<DateOnly,double>>("twr:stored:" + symbol) is {} previous)
                saved[symbol] = previous;
        if (_sharedMarketRepository?.IsConfigured == true && saved.Count < symbols.Count)
        {
            var missing = symbols.Where(s => !saved.ContainsKey(s)).ToArray();
            var restored = await _sharedMarketRepository.ReadDailyBatchAsync(missing,ct);
            foreach (var (symbol,series) in restored)
                saved[symbol] = _cache.Set("twr:stored:" + symbol,series,TimeSpan.FromMinutes(5));
        }
        return saved;
    }

    public async Task<IReadOnlyDictionary<DateOnly,double>> GetClosedPricesAsync(
        string symbol, DateOnly after, DateOnly today, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = $"twr:closes:{symbol}:{after:yyyyMMdd}";
        var previous = _cache.Get<IReadOnlyDictionary<DateOnly,double>>(key);
        if (previous != null && _cache.Get<DateOnly>(key + ":fresh") == today) return previous;
        var stored = _cache.Get<IReadOnlyDictionary<DateOnly,double>>("twr:stored:" + symbol);
        var result = await Application.UseCases.Portfolio.DailyCloseHistory.ReadAsync(
            this, _sharedMarketRepository, symbol, after, today, ct, stored);
        if (result.Count == 0) return previous ?? result;
        var merged = previous == null ? new Dictionary<DateOnly,double>() : new Dictionary<DateOnly,double>(previous);
        foreach (var (day,price) in result) merged.TryAdd(day,price);
        _cache.Set(key, merged, TimeSpan.FromDays(7));
        var local = stored == null ? new Dictionary<DateOnly,double>() : new Dictionary<DateOnly,double>(stored);
        foreach (var (day,price) in merged) local.TryAdd(day,price);
        _cache.Set("twr:stored:" + symbol,local,TimeSpan.FromMinutes(5));
        if (!ct.IsCancellationRequested)
            _cache.Set(key + ":fresh", today, TimeSpan.FromMinutes(30));
        return merged;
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

            payload = Stamp(payload,meta,"yahoo");
            var ttl = IntradayIntervals.Contains(interval) ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(60);
            _cache.Set(cacheKey, payload, ttl);
            return payload;
        }

        if (isIfix)
        {
            var brapiCandles = await FetchBrapiIndexCandlesAsync(clean, range, interval, ct);
            if (brapiCandles is not null)
            {
                var ttl = IntradayIntervals.Contains(interval) ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(60);
                _cache.Set(cacheKey, brapiCandles, ttl);
                return brapiCandles;
            }
        }

        return null;
    }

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

        var token = GetBrapiToken();
        if (!string.IsNullOrWhiteSpace(token)) qs.Add($"token={Uri.EscapeDataString(token)}");

        var url = $"https://brapi.dev/api/quote/list?{string.Join('&', qs)}";
        var client = _httpClientFactory.CreateClient("MarketUpstream");

        try
        {
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return ([], 0, []);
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
            _cache.Set(cacheKey, tuple, TimeSpan.FromMinutes(15));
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

                _cache.Set(cacheKey, items, TimeSpan.FromSeconds(60));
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

        var brapiTask = wantB3
            ? FetchBrapiCatalogAsync(query, brapiType, null, 12, 1, ct)
            : Task.FromResult<(List<SearchResultItem>, int, List<string>)>(([], 0, []));
        var yahooTask = wantGlobal
            ? SearchYahooSymbolsAsync(query, ct)
            : Task.FromResult<List<SearchResultItem>>([]);

        await Task.WhenAll(brapiTask, yahooTask);

        var merged = new Dictionary<string, SearchResultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in brapiTask.Result.Item1) merged[MarketTrace.Key(item)] = item;
        foreach (var item in yahooTask.Result) merged.TryAdd(MarketTrace.Key(item), item);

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
                items = items.Skip((Math.Min(pageNum, 251)-1)*limitNum).Take(limitNum).Select(p => p.Trace == null ? MarketTrace.Attach(p, "preset", DateTimeOffset.UtcNow) : p).ToList(),
                totalCount = items.Count,
                totalKnown = false,
                hasMore = (long)pageNum*limitNum<items.Count,
                sectors = items.Select(i => i.Sector).Distinct().ToList(),
                brapiTokenConfigured = IsBrapiTokenConfigured,
                fetchedAt = DateTimeOffset.UtcNow.ToString("O")
            };
        }

        if (_catalogMode() != "legacy")
            return await CatalogWindow(mf is "fiis" or "etfs" or "acoes" or "bdrs" ? mf : "todos",search,sector,limitNum,pageNum,cursor,ct);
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
            status = "partial", totalKnown = false, hasMore = pageNum < 25 && pageNum * limitNum < totalCount,
            sectors = brapiSectors,
            brapiTokenConfigured = IsBrapiTokenConfigured,
            fetchedAt = DateTimeOffset.UtcNow.ToString("O")
        };
    }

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
                DateTimeOffset.UtcNow.ToString("O")),result,"brapi");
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

    private async Task<(List<ServerCorporateEvent> Events, JsonElement? Meta, List<double> Sparkline)> FetchYahooEventsAndMetaAsync(
        string cleanTicker,
        string range,
        CancellationToken ct)
    {
        foreach (var yahooSym in ToYahooCandidates(cleanTicker))
        {
            using var doc = await FetchYahooChartAsync(yahooSym, range, "1wk", includeEvents: true, ct);
            if (doc is null || !TryGetChartResult0(doc.RootElement, out var res0)) continue;

            var events = new List<ServerCorporateEvent>();
            var currency = res0.TryGetProperty("meta", out var metaEl) &&
                           string.Equals(GetString(metaEl, "currency"), "BRL", StringComparison.OrdinalIgnoreCase)
                ? "BRL"
                : IsBrazilianExchangeTicker(cleanTicker) ? "BRL" : "USD";

            if (res0.TryGetProperty("events", out var evObj) && evObj.ValueKind == JsonValueKind.Object)
            {
                if (evObj.TryGetProperty("dividends", out var divObj) && divObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in divObj.EnumerateObject())
                    {
                        var amount = GetNullableDouble(prop.Value, "amount");
                        var unix = prop.Value.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                            ? dEl.GetInt64()
                            : 0L;
                        if (amount is not > 0 || unix <= 0) continue;
                        var exDate = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        events.Add(new ServerCorporateEvent(
                            $"{cleanTicker}_div_{exDate}_{amount.Value.ToString("F4", CultureInfo.InvariantCulture)}",
                            cleanTicker,
                            "dividend",
                            exDate,
                            null,
                            Math.Round(amount.Value, 6),
                            null,
                            null,
                            null,
                            currency,
                            "yahoo",
                            currency == "BRL" ? "Provento" : "Dividend"));
                    }
                }

                if (evObj.TryGetProperty("splits", out var spObj) && spObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in spObj.EnumerateObject())
                    {
                        var num = GetNullableDouble(prop.Value, "numerator") ?? 0;
                        var den = GetNullableDouble(prop.Value, "denominator") ?? 0;
                        var unix = prop.Value.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                            ? dEl.GetInt64()
                            : 0L;
                        if (num <= 0 || den <= 0 || Math.Abs(num - den) < 0.0001 || unix <= 0) continue;

                        var exDate = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var ratio = GetString(prop.Value, "splitRatio") ?? $"{num}:{den}";
                        var isSmallBonus = num > den && (num / den) < 1.5;
                        var kind = isSmallBonus ? "bonus" : "split";
                        var label = kind == "bonus"
                            ? $"Bonificação {Math.Round(((num / den) - 1d) * 100d)}% ({ratio})"
                            : num > den ? $"Desdobramento {ratio}" : $"Agrupamento {ratio}";

                        events.Add(new ServerCorporateEvent(
                            $"{cleanTicker}_{kind}_{exDate}_{Regex.Replace(ratio, "[^0-9]", "_")}",
                            cleanTicker,
                            kind,
                            exDate,
                            exDate,
                            null,
                            num,
                            den,
                            ratio,
                            currency,
                            "yahoo",
                            label));
                    }
                }
            }

            var sparkline = new List<double>();
            if (res0.TryGetProperty("indicators", out var indEl) &&
                indEl.TryGetProperty("quote", out var qArr) &&
                qArr.ValueKind == JsonValueKind.Array && qArr.GetArrayLength() > 0)
            {
                sparkline = ReadDoubleArray(qArr[0], "close")
                    .Where(v => v is > 0)
                    .Select(v => Math.Round(v!.Value, 2))
                    .TakeLast(12)
                    .ToList();
            }

            events.Sort((a, b) => string.CompareOrdinal(a.ExDate, b.ExDate));
            JsonElement? metaClone = res0.TryGetProperty("meta", out var m) ? m.Clone() : null;
            return (events, metaClone, sparkline);
        }

        return ([], null, []);
    }

    public async Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
        var unique = tickers
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) return result;

        using var sem = new SemaphoreSlim(10);
        var tasks = unique.Select(async ticker =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var perTickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perTickerCts.CancelAfter(TimeSpan.FromSeconds(4));
                var events = await GetCorporateEventsAsync(ticker, "10y", perTickerCts.Token);
                if (events.Count > 0)
                {
                    result[ticker] = events;
                }
            }
            catch
            {
                // Graceful skip per ticker
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        var unique = tickers
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) return result;

        using var sem = new SemaphoreSlim(10);
        var tasks = unique.Select(async ticker =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (_sharedMarketRepository is not null)
                {
                    var cached = await _sharedMarketRepository.GetCachedMonthlyClosesAsync(ticker, TimeSpan.FromDays(7), ct);
                    if (cached is { Count: > 0 })
                    {
                        result[ticker] = cached;
                        return;
                    }
                }

                using var perTickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perTickerCts.CancelAfter(TimeSpan.FromSeconds(4));
                var candles = await GetCandlesAsync(ticker, "10y", "1mo", perTickerCts.Token);
                if (candles is { Bars.Count: > 0 })
                {
                    var monthly = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var bar in candles.Bars)
                    {
                        if (bar.Close <= 0) continue;
                        var dt = DateTimeOffset.FromUnixTimeSeconds(bar.Time).UtcDateTime;
                        var ym = $"{dt.Year:D4}-{dt.Month:D2}";
                        monthly[ym] = Math.Round(bar.Close, 4);
                    }
                    if (monthly.Count > 0)
                    {
                        result[ticker] = monthly;
                        if (_sharedMarketRepository is not null)
                        {
                            try { await _sharedMarketRepository.SaveCachedMonthlyClosesAsync(ticker, monthly, CancellationToken.None); }
                            catch { /* best-effort cache */ }
                        }
                    }
                }
            }
            catch
            {
                // Graceful skip per ticker
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    public async Task<List<ServerCorporateEvent>> GetCorporateEventsAsync(
        string ticker,
        string range,
        CancellationToken ct,
        bool bypassCache = false,
        bool includeOfficialDividends = true, bool publish = true)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!IsSafeSymbol(clean) || IsNonExchangeTicker(clean)) return [];

        var cacheKey = $"events:{clean}|{range}";
        if (!bypassCache && _cache.TryGetValue(cacheKey, out List<ServerCorporateEvent>? cached) && cached is not null)
        {
            return CanonicalizeServerEvents(clean, cached);
        }

        if (!bypassCache && _sharedMarketRepository is not null)
        {
            var persisted = await _sharedMarketRepository.GetCachedCorporateEventsAsync(clean, TimeSpan.FromHours(24), ct);
            if (persisted is { Count: > 0 })
            {
                var canonicalPersisted = CanonicalizeServerEvents(clean, persisted);
                if (canonicalPersisted.Count != persisted.Count)
                {
                    await _sharedMarketRepository.SaveCachedCorporateEventsAsync(clean, canonicalPersisted, ct);
                }
                _cache.Set(cacheKey, canonicalPersisted, TimeSpan.FromHours(6));
                return canonicalPersisted;
            }
        }

        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        upstreamCts.CancelAfter(TimeSpan.FromSeconds(5));
        var uct = upstreamCts.Token;

        var yahooTask = SafeFetchYahooEventsAsync(clean, range, uct);
        var brapiTask = SafeFetchBrapiDetailedQuoteAsync(clean, uct);
        var b3Task = includeOfficialDividends && _b3OfficialService is not null && IsBrazilianExchangeTicker(clean)
            ? SafeFetchB3OfficialDividendsAsync(clean, uct)
            : Task.FromResult<List<ServerCorporateEvent>>([]);
        await Task.WhenAll(yahooTask, brapiTask, b3Task);

        var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.Ordinal);
        foreach (var ev in yahooTask.Result.Events)
        {
            var amt = ev.AmountPerShare.HasValue ? Math.Round(ev.AmountPerShare.Value, 4).ToString("F4", CultureInfo.InvariantCulture) : "0";
            var k = $"{ev.Kind}_{ev.ExDate}_{amt}";
            merged[k] = ev;
        }

        using var brapiDoc = brapiTask.Result;
        if (brapiDoc is not null &&
            brapiDoc.RootElement.TryGetProperty("dividendsData", out var divData) &&
            divData.TryGetProperty("cashDividends", out var cashDivs) &&
            cashDivs.ValueKind == JsonValueKind.Array)
        {
            foreach (var cd in cashDivs.EnumerateArray())
            {
                var rate = GetNullableDouble(cd, "rate");
                var exRaw = GetString(cd, "lastDatePrior") ?? GetString(cd, "paymentDate");
                if (rate is not > 0 || string.IsNullOrWhiteSpace(exRaw) || exRaw.Length < 10) continue;

                var exDate = exRaw[..10];
                var payRaw = GetString(cd, "paymentDate");
                var payDate = !string.IsNullOrWhiteSpace(payRaw) && payRaw.Length >= 10 ? payRaw[..10] : null;
                var labelRaw = GetString(cd, "label") ?? "";
                var upperLabel = labelRaw.ToUpperInvariant();
                var kind = upperLabel.Contains("JCP") || upperLabel.Contains("JRS") ? "jcp" : "dividend";
                var amtKey = Math.Round(rate.Value, 4).ToString("F4", CultureInfo.InvariantCulture);

                merged[$"{kind}_{exDate}_{payDate}_{amtKey}"] = new ServerCorporateEvent(
                    $"{clean}_{kind}_{exDate}_{amtKey}",
                    clean,
                    kind,
                    exDate,
                    payDate,
                    Math.Round(rate.Value, 6),
                    null,
                    null,
                    null,
                    "BRL",
                    "brapi",
                    string.IsNullOrWhiteSpace(labelRaw) ? (kind == "jcp" ? "JCP" : "Dividendo") : labelRaw);
            }
        }

        foreach (var b3Ev in b3Task.Result)
        {
            var amtKey = b3Ev.AmountPerShare.HasValue ? Math.Round(b3Ev.AmountPerShare.Value, 4).ToString("F4", CultureInfo.InvariantCulture) : "0";
            merged[$"{b3Ev.Kind}_{b3Ev.ExDate}_{b3Ev.PaymentDate}_{amtKey}"] = b3Ev;
        }

        var list = CanonicalizeServerEvents(
            clean,
            merged.Values.OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList());
        if (!publish) return list;
        _cache.Set(cacheKey, list, TimeSpan.FromHours(6));
        if (_sharedMarketRepository is not null && list.Count > 0)
        {
            await _sharedMarketRepository.SaveCachedCorporateEventsAsync(clean, list, ct);
        }
        return list;
    }

    public void InvalidateCorporateEventsMemoryCache(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        foreach (var range in AllowedEventRanges)
        {
            _cache.Remove($"events:{clean}|{range}");
        }
    }

    public async Task<DividendSourceProbeResult> ProbeYahooDividendsAsync(string ticker, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            var fetched = await FetchYahooEventsAndMetaAsync(clean, "10y", cts.Token);
            var events = fetched.Events;
            var status = events.Count == 0 ? "empty" : "ok";
            return B3OfficialMarketDataService.BuildProbe("yahoo", status, started, events, events.Count == 0 ? "Yahoo sem eventos." : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("yahoo", "timeout", started, [], "Timeout ao ler o Yahoo.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("yahoo", "error", started, [], ex.Message);
        }
    }

    public async Task<DividendSourceProbeResult> ProbeBrapiDividendsAsync(string ticker, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var doc = await FetchBrapiDetailedQuoteAsync(clean, cts.Token);
            if (doc is null)
            {
                return B3OfficialMarketDataService.BuildProbe("brapi", "empty", started, [], "Brapi sem payload.");
            }

            var events = ParseBrapiCashDividends(clean, doc);
            return B3OfficialMarketDataService.BuildProbe("brapi", events.Count == 0 ? "empty" : "ok", started, events, events.Count == 0 ? "Brapi sem proventos." : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("brapi", "timeout", started, [], "Timeout ao ler a Brapi.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return B3OfficialMarketDataService.BuildProbe("brapi", "error", started, [], ex.Message);
        }
    }

    private static List<ServerCorporateEvent> ParseBrapiCashDividends(string clean, JsonDocument brapiDoc)
    {
        var events = new List<ServerCorporateEvent>();
        if (!brapiDoc.RootElement.TryGetProperty("dividendsData", out var divData) ||
            !divData.TryGetProperty("cashDividends", out var cashDivs) ||
            cashDivs.ValueKind != JsonValueKind.Array)
        {
            return events;
        }

        foreach (var cd in cashDivs.EnumerateArray())
        {
            var rate = GetNullableDouble(cd, "rate");
            var exRaw = GetString(cd, "lastDatePrior") ?? GetString(cd, "paymentDate");
            if (rate is not > 0 || string.IsNullOrWhiteSpace(exRaw) || exRaw.Length < 10) continue;

            var exDate = exRaw[..10];
            var payRaw = GetString(cd, "paymentDate");
            var payDate = !string.IsNullOrWhiteSpace(payRaw) && payRaw.Length >= 10 ? payRaw[..10] : null;
            var labelRaw = GetString(cd, "label") ?? "";
            var upperLabel = labelRaw.ToUpperInvariant();
            var kind = upperLabel.Contains("JCP") || upperLabel.Contains("JRS") ? "jcp" : "dividend";
            var amtKey = Math.Round(rate.Value, 4).ToString("F4", CultureInfo.InvariantCulture);
            events.Add(new ServerCorporateEvent(
                $"{clean}_{kind}_{exDate}_{amtKey}",
                clean,
                kind,
                exDate,
                payDate,
                Math.Round(rate.Value, 6),
                null,
                null,
                null,
                "BRL",
                "brapi",
                string.IsNullOrWhiteSpace(labelRaw) ? (kind == "jcp" ? "JCP" : "Dividendo") : labelRaw));
        }

        return events;
    }

    /// <summary>
    /// Collapses duplicate cash dividends from B3/Yahoo/Brapi/CVM. Splits and bonuses pass through.
    /// </summary>
    public static List<ServerCorporateEvent> CanonicalizeServerEvents(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events)
    {
        if (events.Count <= 1) return events.ToList();

        var cash = new List<(ServerCorporateEvent Event, HistoricalDividendEvent Historical)>();
        var passthrough = new List<ServerCorporateEvent>();
        foreach (var ev in events)
        {
            var historical = TryMapCashEvent(ev);
            if (historical is null)
            {
                passthrough.Add(ev);
                continue;
            }

            cash.Add((ev, historical));
        }

        if (cash.Count <= 1)
        {
            return events.ToList();
        }

        var assetClass = CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(ticker) ? "FIIs" : null;
        var keptIndices = CorporateDividendCanonicalizer.SelectCanonicalIndices(
            cash.Select(x => x.Historical).ToList(),
            assetClass,
            ticker);

        var canonical = keptIndices.Select(i => cash[i].Event).ToList();
        if (cash.Any(c => c.Event.PublicEventId != null))
        {
            var explicitEvents = cash.Where(c => c.Event.PublicEventId != null)
                .GroupBy(c => (c.Event.PublicEventId,c.Event.Installment,c.Event.Kind))
                .Select(g => g.OrderByDescending(c => c.Event.Revision).First().Event);
            canonical = CanonicalizeServerEvents(ticker,cash.Where(c => c.Event.PublicEventId==null)
                .Select(c=>c.Event).ToList()).Concat(explicitEvents).ToList();
        }
        canonical.AddRange(passthrough);
        return canonical
            .OrderBy(e => e.ExDate, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// True when any cash dividend/JCP is missing the official payment date.
    /// A sync fallback must not treat that cache as complete.
    /// </summary>
    public static bool CashEventsLackPaymentDate(IReadOnlyList<ServerCorporateEvent> events) =>
        events.Any(e =>
            (e.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
             e.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase)) &&
            string.IsNullOrWhiteSpace(e.PaymentDate));

    /// <summary>
    /// Merges a fresh official or upstream series into the stored history.
    /// Incoming cash events replace the overlapping window; older months already cached stay.
    /// </summary>
    public static List<ServerCorporateEvent> MergeOfficialDividendHistory(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> existing,
        IReadOnlyList<ServerCorporateEvent> incoming)
    {
        if (incoming.Count == 0)
        {
            return CanonicalizeServerEvents(ticker, existing);
        }

        DateOnly? cutoff = null;
        foreach (var ev in incoming)
        {
            if (!IsCashKind(ev.Kind)) continue;
            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
            {
                continue;
            }

            cutoff = cutoff is null || exDate < cutoff ? exDate : cutoff;
        }

        var kept = new List<ServerCorporateEvent>();
        foreach (var ev in existing)
        {
            if (!IsCashKind(ev.Kind))
            {
                kept.Add(ev);
                continue;
            }

            if (cutoff is null ||
                !DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate) ||
                exDate < cutoff.Value.AddDays(-3))
            {
                kept.Add(ev);
            }
        }

        kept.AddRange(incoming);
        return CanonicalizeServerEvents(ticker, kept);
    }

    private static bool IsCashKind(string kind) =>
        kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
        kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);

    private static HistoricalDividendEvent? TryMapCashEvent(ServerCorporateEvent ev)
    {
        var isDiv = ev.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase);
        var isJcp = ev.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);
        if ((!isDiv && !isJcp) || ev.AmountPerShare is not > 0) return null;
        if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
        {
            return null;
        }

        DateOnly? payDate = null;
        if (!string.IsNullOrWhiteSpace(ev.PaymentDate) &&
            DateOnly.TryParseExact(ev.PaymentDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd))
        {
            payDate = pd;
        }

        return new HistoricalDividendEvent(
            exDate,
            ev.AmountPerShare.Value,
            ev.Currency,
            isJcp,
            payDate,
            ev.Source,
            ev.Label);
    }

    private async Task<(List<ServerCorporateEvent> Events, JsonElement? Meta, List<double> Sparkline)> SafeFetchYahooEventsAsync(
        string clean,
        string range,
        CancellationToken ct)
    {
        try
        {
            return await FetchYahooEventsAndMetaAsync(clean, range, ct);
        }
        catch
        {
            return ([], null, []);
        }
    }

    private async Task<JsonDocument?> SafeFetchBrapiDetailedQuoteAsync(string clean, CancellationToken ct)
    {
        try
        {
            return await FetchBrapiDetailedQuoteAsync(clean, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<ServerCorporateEvent>> SafeFetchB3OfficialDividendsAsync(string clean, CancellationToken ct)
    {
        try
        {
            return _b3OfficialService is not null
                ? await _b3OfficialService.FetchOfficialDividendsAsync(clean, ct)
                : [];
        }
        catch
        {
            return [];
        }
    }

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

        var yahooTask = FetchYahooEventsAndMetaAsync(clean, "5y", ct);
        var brapiTask = FetchBrapiDetailedQuoteAsync(clean, ct);
        var catTask = IsBrazilianExchangeTicker(clean)
            ? FetchBrapiCatalogAsync(clean, null, null, 5, 1, ct)
            : Task.FromResult<(List<SearchResultItem>, int, List<string>)>(([], 0, []));

        await Task.WhenAll(yahooTask, brapiTask, catTask);

        using var brapiDoc = brapiTask.Result;
        var brapiEl = brapiDoc?.RootElement;
        var meta = yahooTask.Result.Meta;
        var listHit = catTask.Result.Item1.FirstOrDefault(i => i.DisplayTicker.Equals(clean, StringComparison.OrdinalIgnoreCase));

        double? price = (brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "regularMarketPrice") : null)
            ?? (meta.HasValue ? GetNullableDouble(meta.Value, "regularMarketPrice") : null)
            ?? listHit?.Price
            ?? (yahooTask.Result.Sparkline.Count > 0 ? yahooTask.Result.Sparkline[^1] : null);

        if (price is not > 0) return null;

        var prevClose = (meta.HasValue ? GetNullableDouble(meta.Value, "previousClose") : null)
            ?? (meta.HasValue ? GetNullableDouble(meta.Value, "chartPreviousClose") : null);

        double? changePct = (brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "regularMarketChangePercent") : null) is { } bChg
            ? Math.Round(bChg, 2)
            : listHit?.ChangePct ?? (prevClose is > 0 ? Math.Round(((price.Value - prevClose.Value) / prevClose.Value) * 100d, 2) : null);

        var cls = ClassifyMarketTicker(
            clean,
            quoteType: (meta.HasValue ? GetString(meta.Value, "instrumentType") : null) ?? listHit?.QuoteType,
            exchange: (meta.HasValue ? GetString(meta.Value, "exchangeName") : null) ?? listHit?.Exchange);

        var events = await GetCorporateEventsAsync(clean, "5y", ct);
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
        double? dy12m = div12mSum > 0 ? Math.Round((div12mSum / price.Value) * 100d, 2) : null;

        JsonElement? keyStats = brapiEl.HasValue && brapiEl.Value.TryGetProperty("defaultKeyStatistics", out var ks) ? ks : null;
        JsonElement? finData = brapiEl.HasValue && brapiEl.Value.TryGetProperty("financialData", out var fd) ? fd : null;
        JsonElement? summaryProfile = brapiEl.HasValue && brapiEl.Value.TryGetProperty("summaryProfile", out var sp) ? sp : null;

        var pl = brapiEl.HasValue && GetNullableDouble(brapiEl.Value, "priceEarnings") is { } plv ? Math.Round(plv, 2) : (double?)null;
        var lpa = brapiEl.HasValue && GetNullableDouble(brapiEl.Value, "earningsPerShare") is { } lpav ? Math.Round(lpav, 2) : (double?)null;
        var pvp = keyStats.HasValue && GetNullableDouble(keyStats.Value, "priceToBook") is > 0 and var pvpv ? Math.Round(pvpv, 2) : (double?)null;
        var vpa = keyStats.HasValue && GetNullableDouble(keyStats.Value, "bookValue") is > 0 and var vpav ? Math.Round(vpav, 2) : (double?)null;
        var roePct = finData.HasValue && GetNullableDouble(finData.Value, "returnOnEquity") is { } roev ? Math.Round(roev * 100d, 2) : (double?)null;

        var mcapRaw = (brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "marketCap") : null) ?? listHit?.MarketCap;
        var valorMercadoBi = mcapRaw is > 0 ? Math.Round(mcapRaw.Value / 1e9, 2) : (double?)null;

        var volRaw = (brapiEl.HasValue ? GetNullableDouble(brapiEl.Value, "regularMarketVolume") : null)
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

        var spark = yahooTask.Result.Sparkline.Count >= 2
            ? yahooTask.Result.Sparkline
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
            new DynamicAssetFundamentals(company ? Field("pl",pl) : null,
                company || assetClass == "FIIs" ? Field("pvp",pvp) : null, company ? Field("lpa",lpa) : null,
                company || assetClass == "FIIs" ? Field("vpa",vpa) : null, valorMercadoBi, null,
                company ? Field("roePct",roePct) : null, dy12m)
                { SessionVolumeUnits = Field("sessionVolumeUnits", volRaw) },
            events,
            brapiEl.HasValue ? "hybrid" : "yahoo",
            brapiEl.HasValue,
            DateTimeOffset.UtcNow.ToString("O"));

        _cache.Set(cacheKey, profile, TimeSpan.FromMinutes(10));
        return profile;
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

