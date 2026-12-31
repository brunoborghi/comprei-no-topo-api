using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The stocks and funds that fit a filter. The provider applies the limits and gives every row that passes.
/// The class, the sector, the text, the order and the page are decided here, over the catalog kept in the shared store:
/// only so the total is exact and an indicator that is restricted does not show through the order.
public sealed class BrapiScreenerReader(BrapiClient client, BrapiCatalog catalog, ILogger<BrapiScreenerReader>? logger = null,
    TimeProvider? clock = null, ISettings? settings = null) : IScreenerReader, IDisposable
{
    private const int PageSize = 200, MaxPages = 10, MaxKept = 200;
    private static readonly TimeSpan Total = TimeSpan.FromSeconds(25);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISettings _settings = settings ?? DefaultSettings.Instance;
    private TimeSpan Fresh => _settings.Seconds("market.screenerSeconds");
    // Apart from the shared cache, so that many combinations do not push out the prices.
    private readonly MemoryCache _kept = new(new MemoryCacheOptions { SizeLimit = MaxKept });
    private readonly ConcurrentDictionary<string, Lazy<Task<Answer?>>> _running = new();

    /// Scale turns the unit of the provider into the one of the contract.
    private sealed record Indicator(string Source, double Scale = 1);

    private static readonly Dictionary<string, Indicator> StockKeys = new()
    {
        ["pl"] = new("trailingPE"),
        ["pvp"] = new("priceToBook"),
        ["dividendYieldPct"] = new("dividendYield", 100),
        ["roePct"] = new("returnOnEquity", 100),
        ["netMarginPct"] = new("netMargin", 100),
        ["ebitdaMarginPct"] = new("ebitdaMargin", 100),
        ["netDebtToEbitda"] = new("netDebtToEbitda"),
        ["evEbitda"] = new("enterpriseToEbitda"),
        ["revenueGrowthPct"] = new("revenueGrowth", 100),
        ["marketCapBn"] = new("marketCap", 1e-9)
    };

    private static readonly Dictionary<string, Indicator> FundKeys = new()
    {
        ["pvp"] = new("priceToNav"),
        ["dividendYieldPct"] = new("dividendYield", 100),
        ["lastDividend"] = new("lastDividend"),
        ["equityBn"] = new("equity", 1e-9),
        ["totalInvestors"] = new("totalInvestors"),
        ["dailyTradedValueMn"] = new("averageDailyTradedValue", 1e-6),
        ["change12mPct"] = new("priceChange12m", 100)
    };

    /// The kinds of the listed funds: the name the provider takes and the one of the catalog.
    private static readonly (string Asked, string SubType)[] ListedKinds = [("fiinfra", "fi-infra"), ("fiagro", "fi-agro"), ("fip", "fip"), ("fidc", "fidc")];

    /// One row of the provider, with the indicators already in the units of the contract. Sector is the segment of a fund.
    private sealed record Row(string Symbol, string? Name, string? SubType, string? Sector, double? Price, double? ChangePct,
        IReadOnlyDictionary<string, double?> Metrics);

    private sealed record Answer(DateTimeOffset At, IReadOnlyList<Row> Rows);

    private sealed record Shown(ScreenerItem Item, string? LongName, string? SourceSector);

    public async Task<SourceReading<ScreenerReading>> ReadAsync(ScreenerQuery query, CancellationToken ct)
    {
        var listed = catalog.ReadAsync(ct);
        var asked = AnswerAsync(query, ct);
        await Task.WhenAll(listed, asked);
        if (await asked is not { } answer) return new(ReadingReasons.NotAvailable);
        var known = await listed;

        var fit = answer.Rows.Select(r => Show(r, query.Market, known)).OfType<Shown>()
            .Where(s => query.Ranges.All(l => l.Value is { Min: null, Max: null } || s.Item.Metrics[l.Key] is { } value &&
                !(value < l.Value.Min) && !(value > l.Value.Max))).ToList();
        IReadOnlyList<string> sectors = [.. fit.Select(s => s.Item.Sector).OfType<string>().Distinct().Order(StringComparer.Ordinal)];
        var sector = query.Sector is { } chosen ? Plain(chosen) : null;
        var found = Sorted(fit.Where(s => Found(s, query.Search) && (sector is null ||
            s.Item.Sector is { } own && Plain(own) == sector || s.SourceSector is { } source && Plain(source) == sector)).Select(s => s.Item), query).ToList();
        var skip = (long)(query.Page - 1) * query.Limit;
        return new ScreenerReading(skip >= found.Count ? [] : [.. found.Skip((int)skip).Take(query.Limit)], found.Count, query.Page,
            skip + query.Limit < found.Count, sectors, "brapi", answer.At.UtcDateTime.ToString("O"));
    }

    /// Null when it is not of the market asked. The catalog knows the class and the provider's row is for what is not in it yet.
    private static Shown? Show(Row row, ScreenerMarket market, TickerCatalog? catalog)
    {
        var listed = catalog?.Find(row.Symbol);
        var assetClass = market switch
        {
            ScreenerMarket.Stocks => "Ações BR",
            ScreenerMarket.RealEstateFunds => "FIIs",
            _ => PortfolioConstants.ListedFunds
        };
        var kind = (listed?.SubType ?? row.SubType) is { } subType ? MarketProxyService.ListedKind(subType) ?? ("", "") : (assetClass, "");
        if (listed?.IsActive == false || kind.Item1 != assetClass) return null;
        // No listed fund has a sector of B3: what tells one from another is the kind, as in the catalog.
        var sector = market == ScreenerMarket.ListedFunds ? kind.Item2 : listed?.Sector ?? row.Sector;
        return new(new(row.Symbol, listed?.Name ?? row.Name ?? row.Symbol, assetClass, sector, row.Price, row.ChangePct,
            row.Metrics.ToDictionary(m => m.Key, m => OfficialIndicators.Restricted(row.Symbol, m.Key) ? null : m.Value)), listed?.LongName, listed?.SourceSector);
    }

    private static bool Found(Shown row, string? search)
    {
        if (search is null) return true;
        var asked = Plain(search);
        return asked.Length > 0 && (row.Item.Symbol.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            Plain(row.Item.Name).Contains(asked, StringComparison.Ordinal) ||
            row.LongName is not null && Plain(row.LongName).Contains(asked, StringComparison.Ordinal));
    }

    /// Without accents, case or punctuation, as in the search of the catalog.
    private static string Plain(string text) => string.Join(' ', string.Concat(text.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' '))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// What is missing goes last in both directions, and the code decides a tie.
    private static IEnumerable<ScreenerItem> Sorted(IEnumerable<ScreenerItem> items, ScreenerQuery query)
    {
        IOrderedEnumerable<ScreenerItem> By<T>(Func<ScreenerItem, T> key, IComparer<T>? comparer = null)
        {
            var present = items.OrderBy(i => key(i) is null);
            return (query.Descending ? present.ThenByDescending(key, comparer) : present.ThenBy(key, comparer)).ThenBy(i => i.Symbol, StringComparer.Ordinal);
        }

        return query.SortBy switch
        {
            "symbol" => By(i => i.Symbol, StringComparer.Ordinal),
            "name" => By(i => Plain(i.Name), StringComparer.Ordinal),
            "price" => By(i => i.Price),
            "changePct" => By(i => i.ChangePct),
            var indicator => By(i => i.Metrics[indicator])
        };
    }

    /// Two readers of the same limits share the requests, and the one who leaves does not stop them for the other.
    private Task<Answer?> AnswerAsync(ScreenerQuery query, CancellationToken ct)
    {
        var limits = Limits(query);
        var key = query.Market + string.Concat(limits.Select(l => string.Create(CultureInfo.InvariantCulture, $"|{l.Key}={l.Value:R}")));
        if (Kept(key) is { } kept) return Task.FromResult<Answer?>(kept);
        return _running.GetOrAdd(key, k => new(() => CollectAsync(k, query.Market, limits))).Value.WaitAsync(ct);
    }

    private Answer? Kept(string key) => _kept.TryGetValue(key, out Answer? kept) && _clock.GetUtcNow() - kept!.At < Fresh ? kept : null;

    /// In a fixed order, so that the same question has the same key.
    private static Dictionary<string, double> Limits(ScreenerQuery query)
    {
        var keys = query.Market == ScreenerMarket.Stocks ? StockKeys : FundKeys;
        var limits = new Dictionary<string, double>();
        foreach (var (key, range) in query.Ranges.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var (source, scale) = keys[key];
            // 15 / 100 is 0.15 and 15 * 0.01 may not be. Money goes in cents at the least.
            double Raw(double value) => scale < 1 ? Math.Round(value * Math.Round(1 / scale), 2) : value / scale;
            if (range.Min is { } min) limits[source + "Min"] = Raw(min);
            if (range.Max is { } max) limits[source + "Max"] = Raw(max);
        }
        return limits;
    }

    /// Never throws. Null when the provider did not answer every page, and then nothing is kept.
    private async Task<Answer?> CollectAsync(string key, ScreenerMarket market, Dictionary<string, double> limits)
    {
        using var limit = new CancellationTokenSource(Total);
        try
        {
            if (Kept(key) is { } kept) return kept;
            var rows = market switch
            {
                ScreenerMarket.Stocks => await PagesAsync(client.ScreenStocksAsync, FromStock, limits, limit.Token),
                ScreenerMarket.RealEstateFunds => await FundsAsync("fii", "fii"),
                _ => await Task.WhenAll(ListedKinds.Select(k => FundsAsync(k.Asked, k.SubType))) is var kinds && kinds.All(k => k is not null)
                    ? [.. kinds.SelectMany(k => k!)] : null
            };
            if (rows is null) return null;
            var answer = new Answer(_clock.GetUtcNow(), [.. rows.DistinctBy(r => r.Symbol)]);
            _kept.Store(key, answer, Fresh);
            return answer;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Buscador não lido. {Market} {Kind}", market, ex.GetType().Name);
            return null;
        }
        finally { _running.TryRemove(key, out _); }

        Task<List<Row>?> FundsAsync(string asked, string subType) =>
            PagesAsync<BrapiScreenedFund>((screen, ct) => client.ScreenFundsOfAsync(asked, screen, ct), f => FromFund(f, subType), limits, limit.Token);
    }

    /// By symbol, because the order of the exchange moves rows between two pages while it is open.
    private async Task<List<Row>?> PagesAsync<T>(Func<BrapiScreen, CancellationToken, Task<BrapiReply<BrapiScreenPage<T>>>> ask, Func<T, Row?> read,
        Dictionary<string, double> limits, CancellationToken ct)
    {
        var rows = new List<Row>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var reply = await ask(new(null, null, "symbol", false, page, PageSize, limits), ct);
            if (reply is not { Answered: true, Value: { } value })
            {
                logger?.LogWarning("Buscador não lido. {Outcome} {Status} {Page}", reply.Outcome, reply.Status, page);
                return null;
            }
            rows.AddRange(value.Results.Select(r => r is null ? null : read(r)).OfType<Row>());
            if (value.Results.Count == 0 || !value.Pagination.HasNextPage && page >= value.Pagination.TotalPages) return rows;
        }
        logger?.LogWarning("Buscador com mais de {Pages} páginas.", MaxPages);
        return null;
    }

    private static Row? FromStock(BrapiScreenedStock stock)
    {
        var m = stock.Metrics;
        return Of(stock.Symbol, stock.Name, stock.SubType, stock.B3Classification?.Sector, stock.Quote, StockKeys, source => source switch
        {
            "trailingPE" => m?.TrailingPE,
            "priceToBook" => m?.PriceToBook,
            "dividendYield" => m?.DividendYield,
            "returnOnEquity" => m?.ReturnOnEquity,
            "netMargin" => m?.NetMargin,
            "ebitdaMargin" => m?.EbitdaMargin,
            "netDebtToEbitda" => m?.NetDebtToEbitda,
            "enterpriseToEbitda" => m?.EnterpriseToEbitda,
            "revenueGrowth" => m?.RevenueGrowth,
            "marketCap" => stock.Quote?.MarketCap,
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        });
    }

    private static Row? FromFund(BrapiScreenedFund fund, string asked)
    {
        var m = fund.Metrics;
        return Of(fund.Symbol, fund.Name, Text(fund.SubType) ?? asked, fund.Fund?.Segment, fund.Quote, FundKeys, source => source switch
        {
            "priceToNav" => m?.PriceToNav,
            "dividendYield" => m?.DividendYield,
            "lastDividend" => m?.LastDividend,
            "equity" => m?.Equity,
            "totalInvestors" => m?.TotalInvestors,
            "averageDailyTradedValue" => m?.AverageDailyTradedValue,
            "priceChange12m" => m?.PriceChange12m,
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        });
    }

    /// Null without a code, or with the one of a fractional lot, which is not an instrument of its own.
    private static Row? Of(string? symbol, string? name, string? subType, string? sector, BrapiTickerQuote? quote,
        Dictionary<string, Indicator> keys, Func<string, double?> value)
    {
        var code = Text(symbol)?.ToUpperInvariant();
        if (code is null || code.EndsWith('F') || !MarketProxyService.IsSafeSymbol(code)) return null;
        // Six places take away only what the change of unit adds: 0.29 * 100 is not 29.
        return new(code, Text(name), Text(subType)?.ToLowerInvariant(), Text(sector), quote?.LastPrice, quote?.ChangePercent,
            keys.ToDictionary(k => k.Key, k => value(k.Value.Source) is { } raw ? Math.Round(raw * k.Value.Scale, 6) : (double?)null));
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose() => _kept.Dispose();
}
