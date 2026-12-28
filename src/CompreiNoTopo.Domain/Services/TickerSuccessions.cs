namespace CompreiNoTopo.Domain.Services;

/// Documented changes of trading code. A pair only applies when the ledger has both legs on the
/// same day; nothing is inferred from a price or a date alone.
public static class TickerSuccessions
{
    private static readonly (string From, string To, string Document)[] Catalog =
    [
        // Merger of IRSA Propiedades Comerciales into IRSA, 0.56 GDS for each ADS.
        ("IRCP", "IRS", "https://www.sec.gov/Archives/edgar/data/1128173/000165495421013505/form6k.htm")
    ];

    public static string? Before(string ticker) =>
        Catalog.FirstOrDefault(c => string.Equals(c.To, ticker, StringComparison.OrdinalIgnoreCase)).From;
}
