using System.Text.RegularExpressions;

namespace CompreiNoTopo.Application.UseCases.Market;

public static partial class MarketSymbols
{
    private static readonly string[] NonExchangePrefixes =
    [
        "TD-", "TESOURO-", "RDB-", "CDB-", "LCI-", "LCA-", "LFT", "NTN", "LTN", "VGBL", "PGBL", "PREV", "CRI-", "CRA-"
    ];

    /// The coins the market feed quotes in dollars as SYMBOL-USD.
    public static IReadOnlySet<string> CryptoBases { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "BTC", "ETH", "SOL", "BNB", "XRP", "ADA", "DOGE", "AVAX", "LINK", "LTC", "DOT", "MATIC", "POL", "TRX", "UNI"
    };

    public static IReadOnlySet<string> AllowedRanges { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "1d", "5d", "1mo", "3mo", "6mo", "1y", "2y", "5y", "ytd"
    };

    public static IReadOnlySet<string> AllowedEventRanges { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "1y", "2y", "5y", "10y", "max"
    };

    public static IReadOnlySet<string> AllowedIntervals { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "1m", "2m", "5m", "15m", "30m", "60m", "1h", "1d", "1wk", "1mo"
    };

    // Explicit timeout keeps generated matchers independent of process-wide regex settings.
    [GeneratedRegex(@"^[\^A-Z0-9.=_-]{1,16}$", RegexOptions.Compiled, 1000)]
    private static partial Regex SafeSymbolRegex();

    public static bool IsSafeSymbol(string? symbol) =>
        !string.IsNullOrWhiteSpace(symbol) &&
        !symbol.Contains("..", StringComparison.Ordinal) &&
        SafeSymbolRegex().IsMatch(symbol.Trim().ToUpperInvariant());

    public static bool IsNonExchangeTicker(string ticker) =>
        NonExchangePrefixes.Any(p => ticker.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3,7}$", RegexOptions.Compiled, 1000)]
    private static partial Regex SafeB3TickerRegex();

    public static bool IsValidB3Ticker(string? ticker) =>
        !string.IsNullOrWhiteSpace(ticker) && SafeB3TickerRegex().IsMatch(ticker.Trim().ToUpperInvariant());

    private static readonly HashSet<string> KnownShortTickers = new(StringComparer.OrdinalIgnoreCase)
    {
        "O", "KO", "PG", "V", "MA", "GE", "GM", "HD", "BA", "GS", "F", "T", "MU", "NU", "XP"
    };

    [GeneratedRegex(@"^[A-Z0-9.-]{1,14}$", RegexOptions.Compiled, 1000)]
    private static partial Regex LogoTickerRegex();

    public static bool IsValidLogoTicker(string ticker) => LogoTickerRegex().IsMatch(ticker);

    public static bool IsSkippedLogoTicker(string ticker) =>
        IsNonExchangeTicker(ticker) ||
        (ticker.Length <= 2 && !KnownShortTickers.Contains(ticker));
}
