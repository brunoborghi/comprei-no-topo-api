using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Settings;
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

    private static readonly HashSet<string> IntradayIntervals = new(StringComparer.OrdinalIgnoreCase)
    {
        "1m", "2m", "5m", "15m", "30m", "60m", "1h"
    };

    // What is known of each symbol without asking a source. The list in force is the one of the settings.
    private static readonly Dictionary<string, SearchResultItem> KnownDiscovery = new SearchResultItem[]
    {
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
    }.ToDictionary(i => i.Symbol, StringComparer.Ordinal);

    private List<SearchResultItem> GlobalDiscoveryPresets => [.. _settings.List("lists.discovery").Select(DiscoveryOf).OfType<SearchResultItem>()];

    /// A symbol that is not known here goes with its own code as the name. An index or a currency is not an asset to discover.
    private static SearchResultItem? DiscoveryOf(string symbol)
    {
        if (KnownDiscovery.TryGetValue(symbol, out var known)) return known;
        if (!IsSafeSymbol(symbol) || symbol.StartsWith('^') || symbol.Contains('=')) return null;
        var (assetClass, currency) = ClassifyMarketTicker(symbol);
        var crypto = assetClass == "Cripto";
        var ticker = symbol.EndsWith(".SA", StringComparison.Ordinal) ? symbol[..^3]
            : crypto && symbol.EndsWith("-USD", StringComparison.Ordinal) ? symbol[..^4] : symbol;
        return new(symbol, ticker, ticker, crypto ? "Crypto" : currency == "BRL" ? "B3" : "Global",
            crypto ? "CRYPTOCURRENCY" : "EQUITY", assetClass, currency, crypto ? "Criptoativos" : assetClass);
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ISharedMarketRepository? _sharedMarketRepository;
    private readonly B3OfficialMarketDataService? _b3OfficialService;
    private readonly MarketSessions _sessions;
    private readonly ITradingCalendar? _calendar;
    private readonly BrapiClient _brapi;
    private readonly BrapiCatalog _tickers;
    private readonly TimeProvider _clock;
    private readonly ISettings _settings;

    /// Which source is asked first for the data of B3.
    internal MarketSourcePolicy Sources { get; }

    public MarketProxyService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ISharedMarketRepository? sharedMarketRepository = null,
        B3OfficialMarketDataService? b3OfficialService = null, Func<string?>? catalogMode = null,
        ITradingCalendar? calendar = null,
        Func<string?>? brapiToken = null, Func<string?>? brapiBudget = null,
        Func<string?>? brapiDailyBudget = null, Func<string?>? brapiQuoteBudget = null,
        BrapiClient? brapi = null, MarketSourcePolicy? sources = null, BrapiCatalog? tickers = null, TimeProvider? clock = null, ISettings? settings = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _sharedMarketRepository = sharedMarketRepository;
        _b3OfficialService = b3OfficialService;
        _calendar = calendar;
        _sessions = new(settings ?? DefaultSettings.Instance, clock ?? TimeProvider.System, calendar);
        _catalogMode = catalogMode ?? (() => Environment.GetEnvironmentVariable("MARKET_CATALOG_MODE"));
        _brapi = brapi ?? new(httpClientFactory, new(cache, sharedMarketRepository, brapiDailyBudget, brapiQuoteBudget, brapiBudget), brapiToken);
        Sources = sources ?? new();
        _tickers = tickers ?? new(_brapi, sharedMarketRepository);
        _clock = clock ?? TimeProvider.System;
        _settings = settings ?? DefaultSettings.Instance;
    }

    public bool IsBrapiTokenConfigured => _brapi.Configured;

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

        if (string.Equals(brapiSubType, "etf", StringComparison.OrdinalIgnoreCase) ||
            IsBrazilianExchangeTicker(upper) && string.Equals(quoteType, "ETF", StringComparison.OrdinalIgnoreCase))
            return ("ETFs", "BRL");

        if (string.Equals(brapiType, "fund", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(brapiSubType, "fii", StringComparison.OrdinalIgnoreCase) ||
            FiiOrEtf11Regex().IsMatch(upper))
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
