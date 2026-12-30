using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Infrastructure.Market;

// The catalog and the search over the list of tickers kept in the shared store.
public sealed partial class MarketProxyService
{
    /// The class and the kind of one listed instrument. Null when it is not one the product shows.
    /// The contract has no class for the listed funds that are not real estate ones: they go to the last class,
    /// for which the app does not choose by itself, and the kind tells the subtype.
    internal static (string Class, string Quote)? ListedKind(string? subType) => subType switch
    {
        "stock" or "unit" => ("Ações BR", "EQUITY"),
        "fii" => ("FIIs", "FII"),
        "etf" => ("ETFs", "ETF"),
        "bdr" => ("BDRs", "BDR"),
        "fi-infra" or "fi-agro" or "fip" or "fidc" => ("Previdência / Outros", subType.ToUpperInvariant()),
        _ => null
    };

    private static string? ListedClass(string market) => market switch
    {
        "acoes" => "Ações BR",
        "fiis" => "FIIs",
        "etfs" => "ETFs",
        "bdrs" => "BDRs",
        _ => null
    };

    /// Without accents, case or punctuation: the endpoints take the comma out of what they receive.
    private static string Plain(string text) => string.Join(' ', string.Concat(text.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' '))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static bool Found(CatalogTicker row, string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        var asked = Plain(search);
        return asked.Length > 0 && (row.Symbol.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
            Plain(row.Name).Contains(asked, StringComparison.Ordinal) ||
            row.LongName is not null && Plain(row.LongName).Contains(asked, StringComparison.Ordinal));
    }

    private static IEnumerable<CatalogTicker> Listed(TickerCatalog catalog, string? assetClass) =>
        catalog.Rows.Where(r => r.IsActive != false && ListedKind(r.SubType) is { } kind && (assetClass is null || kind.Class == assetClass));

    private SearchResultItem ToItem(CatalogTicker row, TickerCatalog catalog)
    {
        var (assetClass, quote) = ListedKind(row.SubType) ?? ("Ações BR", "EQUITY");
        // The move of another day is not today's.
        return MarketTrace.Attach(new(row.Symbol, row.Symbol, row.Name, "B3", quote, assetClass, "BRL", row.Sector ?? assetClass,
            row.Price, _tickers.IsToday(catalog) ? row.ChangePct : null, row.Volume, row.MarketCap), "brapi", catalog.CollectedAt);
    }

    private async Task<object> StoredCatalogAsync(string market, string? search, string? sector, int size, int page, string? cursor, CancellationToken ct)
    {
        object Result(string status, TickerCatalog? catalog, List<SearchResultItem> items, int total, int unknown, string revision,
            string? next, IReadOnlyList<string> sectors) => new
            {
                items,
                totalCount = total,
                rawTotal = catalog is null ? (int?)null : total + unknown,
                eligibleTotal = catalog is null ? (int?)null : total,
                unknownCount = unknown,
                rawRead = total + unknown,
                totalKnown = catalog is not null,
                status,
                revision,
                nextCursor = next,
                hasMore = next != null,
                sectors,
                brapiTokenConfigured = IsBrapiTokenConfigured,
                fetchedAt = (catalog?.CollectedAt ?? _tickers.Now).ToString("O")
            };

        if (await _tickers.ReadAsync(ct) is not { } catalog) return Result("interrupted", null, [], 0, 0, "", null, []);
        // A cursor is good for one page of one question over one collection.
        var revision = catalog.CollectedAt.UtcTicks.ToString("x", CultureInfo.InvariantCulture);
        string Cursor(int number) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', revision, market, search, sector, size, number))))[..32];
        if (cursor != null && cursor != Cursor(page)) return Result("expired", catalog, [], 0, 0, revision, null, []);

        var listed = Listed(catalog, ListedClass(market)).ToList();
        var asked = string.IsNullOrWhiteSpace(sector) ? null : Plain(sector);
        bool Matches(CatalogTicker r) => Found(r, search) && (asked is null ||
            r.Sector is not null && Plain(r.Sector) == asked || r.SourceSector is not null && Plain(r.SourceSector) == asked);
        var found = listed.Where(Matches);
        var rows = (market == "acoes" && search is null ? found.OrderByDescending(r => r.MarketCap) : found.OrderByDescending(r => r.Volume))
            .ThenBy(r => r.Symbol, StringComparer.Ordinal).ToList();
        // A warrant is known and left out. What has no known kind is counted, not guessed.
        var unknown = catalog.Rows.Count(r => r.IsActive != false && r.SubType != "warrant" && ListedKind(r.SubType) is null && Matches(r));
        var more = (long)page * size < rows.Count;
        return Result(more ? "continue" : "end", catalog,
            (long)(page - 1) * size >= rows.Count ? [] : [.. rows.Skip((page - 1) * size).Take(size).Select(r => ToItem(r, catalog))],
            rows.Count, unknown, revision, more ? Cursor(page + 1) : null,
            [.. listed.Select(r => r.Sector).OfType<string>().Distinct().Order(StringComparer.Ordinal)]);
    }

    private async Task<List<SearchResultItem>> SearchCatalogAsync(string query, string market, CancellationToken ct)
    {
        if (await _tickers.ReadAsync(ct) is not { } catalog) return [];
        var code = query.Trim();
        return [.. Listed(catalog, ListedClass(market)).Where(r => Found(r, query))
            .OrderByDescending(r => r.Symbol.Equals(code, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Symbol.StartsWith(code, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Volume).ThenBy(r => r.Symbol, StringComparer.Ordinal)
            .Take(12).Select(r => ToItem(r, catalog))];
    }

    /// The same instrument found by the other source: the catalog knows its class, the other one guesses by the code.
    private async Task<List<SearchResultItem>> AsListedAsync(List<SearchResultItem> items, CancellationToken ct) =>
        await _tickers.PeekAsync(ct) is not { } catalog ? items : [.. items.Select(i =>
            i.Symbol.EndsWith(".SA", StringComparison.Ordinal) && catalog.Find(BrapiSymbols.Canonical(i.Symbol)) is { } row &&
            ListedKind(row.SubType) is not null ? ToItem(row, catalog) : i)];
}
