namespace CompreiNoTopo.Application.DTOs;

/// One instrument listed on B3. Sector is the classification of the exchange; SourceSector is the one of the provider,
/// in English. The price is the one of the collection. A field the provider leaves null stays null.
public sealed record CatalogTicker(string Symbol, string Name, string? LongName, string? SubType, string? Sector, string? SourceSector,
    string? Isin, string? LogoUrl, bool? IsActive, double? Price, double? ChangePct, double? Volume, double? MarketCap);

/// Every instrument of one collection.
public sealed class TickerCatalog(DateTimeOffset collectedAt, IReadOnlyList<CatalogTicker> rows)
{
    private readonly Dictionary<string, CatalogTicker> _bySymbol = rows.ToDictionary(r => r.Symbol, StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset CollectedAt { get; } = collectedAt;
    public IReadOnlyList<CatalogTicker> Rows { get; } = rows;
    public CatalogTicker? Find(string symbol) => _bySymbol.GetValueOrDefault(symbol);
}

/// ConversionRatio is the new shares for each old one, null when the provider did not confirm it.
public sealed record TickerRename(string OldSymbol, string NewSymbol, string? EffectiveDate, double? ConversionRatio);

/// The changes of trading code the provider knows and the ledger does not. It is only a notice: no code is changed.
/// Null means never collected, which is not the same as no change.
public sealed record TickerRenameNotice(string? CheckedAt, IReadOnlyList<TickerRename>? Pending);

/// A list kept whole in the shared store. Each part is a JSON array small enough for one document.
public sealed record SharedList(DateTimeOffset CollectedAt, IReadOnlyList<string> Parts);
