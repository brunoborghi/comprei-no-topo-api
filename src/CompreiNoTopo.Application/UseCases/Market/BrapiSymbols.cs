namespace CompreiNoTopo.Application.UseCases.Market;

/// The only conversion between the ticker the ledger has, the symbol brapi takes and the one Yahoo takes.
public static class BrapiSymbols
{
    private const string YahooSuffix = ".SA";

    /// PETR4 for PETR4, petr4 and PETR4.SA. The fund index loses the caret some feeds give it, the others keep theirs.
    public static string Canonical(string? symbol)
    {
        var clean = symbol?.Trim().ToUpperInvariant() ?? "";
        if (clean.EndsWith(YahooSuffix, StringComparison.Ordinal)) clean = clean[..^YahooSuffix.Length];
        return clean == "^IFIX" ? "IFIX" : clean;
    }

    public static string ToBrapi(string? symbol) => Canonical(symbol);

    /// Only for a symbol already known to be of B3: nothing here tells PETR4 from a foreign ticker.
    public static string ToYahoo(string? symbol) =>
        Canonical(symbol) is var clean && (clean.Length == 0 || clean[0] == '^') ? clean : clean + YahooSuffix;
}
