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

public sealed partial class MarketProxyService : ILiveQuoteProvider, IMarketDiscovery
{
    Task<List<ServerCorporateEvent>> IMarketDiscovery.ReadEventsAsync(string ticker, string range, CancellationToken ct)
        => GetCorporateEventsAsync(ticker, range, ct);

    public static bool IsSafeSymbol(string? symbol) => MarketSymbols.IsSafeSymbol(symbol);
    public static bool IsNonExchangeTicker(string ticker) => MarketSymbols.IsNonExchangeTicker(ticker);

    private static readonly string[] YahooHosts =
    [
        "https://query1.finance.yahoo.com",
        "https://query2.finance.yahoo.com"
    ];

    private static readonly HashSet<string> FreeBrapiTickers = new(StringComparer.OrdinalIgnoreCase)
    {
        "PETR4", "VALE3", "ITUB4", "MGLU3"
    };

    private static readonly IReadOnlySet<string> CryptoBaseTickers = MarketSymbols.CryptoBases;

    private static readonly HashSet<string> KnownB3Etfs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOVA11", "IVVB11", "SMAL11", "HASH11", "DIVO11", "IMAB11", "NASD11", "SPXI11", "GOLD11",
        "B5P211", "XFIX11", "FIXA11", "LFTS11", "QBTC11", "QETH11", "WRLD11", "NDIV11", "IRFM11",
        "TECK11", "MATB11", "FIND11", "BRAX11", "PIBB11", "SMALL11", "GOVE11", "ECOO11", "EURP11",
        "XINA11", "ACWI11", "SVAL11", "BOVV11", "BOVB11", "BBSD11", "DEFI11", "WEB311"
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
    private readonly Func<string?> _brapiToken;
    private readonly Func<string?> _brapiBudget;
    private readonly Func<string?> _brapiDailyBudget;
    private readonly Func<string?> _brapiQuoteBudget;

    public MarketProxyService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ISharedMarketRepository? sharedMarketRepository = null,
        B3OfficialMarketDataService? b3OfficialService = null, Func<string?>? catalogMode = null,
        Func<string?>? brapiToken = null, Func<string?>? brapiBudget = null,
        Func<string?>? brapiDailyBudget = null, Func<string?>? brapiQuoteBudget = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _sharedMarketRepository = sharedMarketRepository;
        _b3OfficialService = b3OfficialService;
        _catalogMode = catalogMode ?? (() => Environment.GetEnvironmentVariable("MARKET_CATALOG_MODE"));
        _brapiToken = brapiToken ?? GetBrapiToken;
        _brapiBudget = brapiBudget ?? (() => Environment.GetEnvironmentVariable("BRAPI_RECONCILE_BUDGET"));
        _brapiDailyBudget = brapiDailyBudget ?? (() => Environment.GetEnvironmentVariable("BRAPI_DAILY_BUDGET"));
        _brapiQuoteBudget = brapiQuoteBudget ?? (() => Environment.GetEnvironmentVariable("BRAPI_QUOTE_DAILY_BUDGET"));
    }

    public bool IsBrapiTokenConfigured => !string.IsNullOrWhiteSpace(_brapiToken());

    public static string? GetBrapiToken() => NormalizeBrapiToken(Environment.GetEnvironmentVariable("BRAPI_TOKEN"));

    /// A secret saved with a byte order mark or a stray character cannot go in a header:
    /// every request would fail before leaving and delay the other sources.
    public static string? NormalizeBrapiToken(string? raw)
    {
        var token = raw?.Trim().Trim('\uFEFF').Trim();
        return string.IsNullOrWhiteSpace(token) || token == "MY_BRAPI_TOKEN" ||
            token.Any(c => c is < '!' or > '~') ? null : token;
    }

    public static bool BrapiTokenRejected =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BRAPI_TOKEN")) &&
        Environment.GetEnvironmentVariable("BRAPI_TOKEN")!.Trim() != "MY_BRAPI_TOKEN" && GetBrapiToken() == null;

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}(3|4|5|6|7|8|11|12|13|31|32|33|34|35|39)$", RegexOptions.Compiled)]
    private static partial Regex B3TickerRegex();

    [GeneratedRegex(@"^[A-Z]{4}(32|33|34|35|39)$", RegexOptions.Compiled)]
    private static partial Regex BdrTickerRegex();

    [GeneratedRegex(@"^[A-Z]{4}11$", RegexOptions.Compiled)]
    private static partial Regex FiiOrEtf11Regex();

    [GeneratedRegex(@"^[A-Z]{4}\d{1,2}F$", RegexOptions.Compiled)]
    private static partial Regex FractionalB3Regex();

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
}
