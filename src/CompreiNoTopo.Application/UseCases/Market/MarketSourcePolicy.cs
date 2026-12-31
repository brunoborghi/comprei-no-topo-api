namespace CompreiNoTopo.Application.UseCases.Market;

public enum MarketOrigin { B3, Other }

public enum MarketData { Quote, Candles, Dividends, QuantityEvents, MonthlyClose, Catalog, Profile }

/// Stored is the last value kept, with its own date.
public enum MarketSource { Brapi, Yahoo, B3, Cvm, Cotahist, Stored }

/// The order in which the sources of each kind of data are asked. Setting is MARKET_B3_PRIMARY:
/// "brapi" or "yahoo" moves every kind of B3 data at once, and anything else keeps the default of each kind.
public sealed class MarketSourcePolicy(Func<string?>? setting = null)
{
    /// The kinds whose default is already brapi. Each delivery that moves a source adds its own here.
    private static readonly HashSet<MarketData> Moved = [MarketData.Quote, MarketData.Candles, MarketData.Dividends,
        MarketData.QuantityEvents, MarketData.Catalog, MarketData.Profile];

    /// True when the B3 data of this kind asks brapi before the other sources.
    public bool BrapiFirst(MarketData data) => setting?.Invoke()?.Trim().ToLowerInvariant() switch
    {
        "brapi" => true,
        "yahoo" => false,
        _ => Moved.Contains(data)
    };

    public IReadOnlyList<MarketSource> Order(MarketOrigin origin, MarketData data)
    {
        // Brapi has nothing listed abroad, and its coins and currencies are not used.
        if (origin != MarketOrigin.B3) return [MarketSource.Yahoo];
        var brapi = BrapiFirst(data);
        return data switch
        {
            MarketData.Quote or MarketData.Candles => brapi
                ? [MarketSource.Brapi, MarketSource.Yahoo, MarketSource.Stored]
                : [MarketSource.Yahoo, MarketSource.Brapi, MarketSource.Stored],
            MarketData.Dividends => brapi
                ? [MarketSource.Brapi, MarketSource.B3, MarketSource.Yahoo, MarketSource.Cvm]
                : [MarketSource.B3, MarketSource.Brapi, MarketSource.Yahoo, MarketSource.Cvm],
            MarketData.QuantityEvents => brapi
                ? [MarketSource.Brapi, MarketSource.Yahoo]
                : [MarketSource.Yahoo, MarketSource.Brapi],
            // The official file stays ahead in both until the closes are compared month by month.
            MarketData.MonthlyClose => brapi
                ? [MarketSource.Cotahist, MarketSource.Brapi]
                : [MarketSource.Cotahist, MarketSource.Yahoo],
            // One source with two lists: the setting chooses between the whole one, stored, and the older one, asked each time.
            MarketData.Catalog => brapi ? [MarketSource.Brapi, MarketSource.Stored] : [MarketSource.Brapi],
            MarketData.Profile => brapi
                ? [MarketSource.Brapi, MarketSource.Yahoo, MarketSource.Stored]
                : [MarketSource.Yahoo, MarketSource.Brapi, MarketSource.Stored],
            _ => throw new ArgumentOutOfRangeException(nameof(data))
        };
    }
}
