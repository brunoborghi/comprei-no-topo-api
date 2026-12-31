using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The v2 routes of brapi. Every request to the provider goes through SendAsync, the older routes included.
public sealed class BrapiClient(IHttpClientFactory http, BrapiBudget budget, Func<string?>? token = null,
    ILogger<BrapiClient>? logger = null) : IBrapiUsageReader
{
    public const string Upstream = "BrapiUpstream";
    private const string Api = "https://brapi.dev/api/v2/";
    private const int TickerPage = 2000, FundPage = 100, CompanyPage = 100, MaxPages = 20;
    private static readonly TimeSpan Total = TimeSpan.FromSeconds(10), Attempt = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<string?> _token = token ?? MarketProxyService.GetBrapiToken;

    public BrapiBudget Budget => budget;

    public bool Configured => !string.IsNullOrWhiteSpace(_token());

    public Task<BrapiUsage> ReadUsageAsync(CancellationToken ct) => budget.ReadAsync(Configured, ct);

    public Task<BrapiUsageHistory> ReadHistoryAsync(int days, CancellationToken ct) => budget.ReadHistoryAsync(days, ct);

    private Task<BrapiBatch<T>> InBatchesAsync<T>(IEnumerable<string> symbols, Func<string[], Task<BrapiReply<IReadOnlyList<T>>>> ask) =>
        BrapiBatcher.RunAsync(symbols, ask, budget.BatchSize);

    /// The key travels only in the header, and a refusal for quota silences the provider until the time it gave.
    /// Null means that nothing was sent. Without a use the request is one the provider does not count.
    internal async Task<HttpResponseMessage?> SendAsync(string url, bool authorized, BrapiUse? use, CancellationToken ct,
        string upstream = Upstream)
    {
        var key = authorized ? _token() : null;
        if (budget.Paused(authorized))
        {
            if (key is not null && use is { } held) budget.Refuse(held);
            return null;
        }
        using var slot = key is null ? null : await budget.EnterAsync(ct);
        if (key is not null && (use is { } spent ? !await budget.SpendAsync(spent, ct) : budget.Paused(true))) return null;
        var client = http.CreateClient(upstream);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var response = await client.SendAsync(request, ct);
        if (key is not null) budget.Observe(response.Headers);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) await budget.PauseAsync(authorized, response.Headers.RetryAfter, ct);
        return response;
    }

    // Prices and history

    public Task<BrapiBatch<BrapiRow<BrapiQuote>>> QuotesAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        RowsAsync<BrapiQuote>("stocks/quote", symbols, [], BrapiUse.Quote, ct);

    public Task<BrapiBatch<BrapiRow<BrapiSeries>>> HistoryAsync(IEnumerable<string> symbols, string range, string interval,
        bool includeRaw, CancellationToken ct) =>
        RowsAsync<BrapiSeries>("stocks/historical", symbols,
            [("range", range), ("interval", interval), ("includeRaw", includeRaw ? "true" : null)], BrapiUse.History, ct);

    public Task<BrapiBatch<BrapiRow<BrapiSeries>>> HistoryAsync(IEnumerable<string> symbols, DateOnly from, DateOnly to, string interval,
        bool includeRaw, CancellationToken ct) =>
        RowsAsync<BrapiSeries>("stocks/historical", symbols,
            [("startDate", Day(from)), ("endDate", Day(to)), ("interval", interval), ("includeRaw", includeRaw ? "true" : null)],
            BrapiUse.History, ct);

    // Income. The provider refuses a fund in the route of the shares, and the whole batch with it.

    public Task<BrapiBatch<BrapiRow<BrapiDividends>>> DividendsAsync(IEnumerable<string> symbols, DateOnly? from, CancellationToken ct) =>
        RowsAsync<BrapiDividends>("stocks/dividends", symbols, [("startDate", Day(from)), ("includeRaw", "true")], BrapiUse.Events, ct);

    /// Without a start the provider answers only the last twelve months.
    public Task<BrapiBatch<BrapiFundDividend>> RealEstateDividendsAsync(IEnumerable<string> symbols, DateOnly from, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => GetAsync("fii/dividends", [("symbols", List(batch)), ("startDate", Day(from))],
            true, BrapiUse.Events, root => Read<IReadOnlyList<BrapiFundDividend>>(root, "dividends"), ct, []));

    public Task<BrapiBatch<BrapiFundDividend>> FundDividendsAsync(IEnumerable<string> symbols, DateOnly? from, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => PagesAsync<BrapiFundDividend>("funds/dividends", "dividends",
            [("symbols", List(batch)), ("startDate", Day(from))], FundPage, true, BrapiUse.Events, ct));

    // Profile

    public Task<BrapiBatch<BrapiRow<BrapiProfile>>> ProfilesAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        RowsAsync<BrapiProfile>("stocks/profile", symbols, [], BrapiUse.Profile, ct);

    public Task<BrapiBatch<BrapiRow<BrapiStatistics>>> StatisticsAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        RowsAsync<BrapiStatistics>("stocks/statistics", symbols, [], BrapiUse.Profile, ct);

    public Task<BrapiBatch<BrapiRow<BrapiFinancialData>>> FinancialDataAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        RowsAsync<BrapiFinancialData>("stocks/financial-data", symbols, [], BrapiUse.Profile, ct);

    // Statements. They are detail, the first use to stop when the quota of the month is near its end.

    public Task<BrapiBatch<BrapiRow<IReadOnlyList<BrapiIncomeStatement>>>> IncomeStatementsAsync(IEnumerable<string> symbols,
        StatementPeriod period, DateOnly? from, CancellationToken ct) =>
        PeriodsAsync<BrapiIncomeStatement>("stocks/income-statement", symbols, [], period, from, ct);

    public Task<BrapiBatch<BrapiRow<IReadOnlyList<BrapiBalanceSheet>>>> BalanceSheetsAsync(IEnumerable<string> symbols,
        StatementPeriod period, DateOnly? from, CancellationToken ct) =>
        PeriodsAsync<BrapiBalanceSheet>("stocks/balance-sheet", symbols, [], period, from, ct);

    public Task<BrapiBatch<BrapiRow<IReadOnlyList<BrapiCashFlow>>>> CashFlowsAsync(IEnumerable<string> symbols,
        StatementPeriod period, DateOnly? from, CancellationToken ct) =>
        PeriodsAsync<BrapiCashFlow>("stocks/cash-flow", symbols, [], period, from, ct);

    public Task<BrapiBatch<BrapiRow<IReadOnlyList<BrapiFinancialData>>>> FinancialHistoryAsync(IEnumerable<string> symbols,
        StatementPeriod period, DateOnly? from, CancellationToken ct) =>
        PeriodsAsync<BrapiFinancialData>("stocks/financial-data", symbols, [("mode", "history")], period, from, ct);

    private Task<BrapiBatch<BrapiRow<IReadOnlyList<T>>>> PeriodsAsync<T>(string route, IEnumerable<string> symbols, (string, string?)[] query,
        StatementPeriod period, DateOnly? from, CancellationToken ct) =>
        RowsAsync<IReadOnlyList<T>>(route, symbols,
            [.. query, ("period", period == StatementPeriod.Quarterly ? "quarterly" : "annual"), ("startDate", Day(from))], BrapiUse.Detail, ct);

    // Real estate funds

    public Task<BrapiBatch<BrapiFiiIndicators>> FiiIndicatorsAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        FundsAsync<BrapiFiiIndicators>("fii/indicators", "fiis", symbols, [], ct);

    /// Without a start the provider answers only the last twelve months. Newest first.
    public Task<BrapiBatch<BrapiFiiMonth>> FiiIndicatorsHistoryAsync(IEnumerable<string> symbols, DateOnly from, CancellationToken ct) =>
        FundsAsync<BrapiFiiMonth>("fii/indicators/history", "history", symbols, [("startDate", Day(from))], ct);

    public Task<BrapiBatch<BrapiFiiProperties>> FiiPropertiesAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        FundsAsync<BrapiFiiProperties>("fii/properties", "fiis", symbols, [], ct);

    public Task<BrapiBatch<BrapiFiiPropertiesQuarter>> FiiPropertiesHistoryAsync(IEnumerable<string> symbols, DateOnly from, CancellationToken ct) =>
        FundsAsync<BrapiFiiPropertiesQuarter>("fii/properties/history", "history", symbols, [("startDate", Day(from))], ct);

    public Task<BrapiBatch<BrapiFiiPortfolio>> FiiPortfolioAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        FundsAsync<BrapiFiiPortfolio>("fii/portfolio", "fiis", symbols, [("include", "allocations")], ct);

    private Task<BrapiBatch<T>> FundsAsync<T>(string route, string list, IEnumerable<string> symbols, (string, string?)[] query, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => GetAsync(route, [("symbols", List(batch)), .. query], true, BrapiUse.Detail,
            root => Read<IReadOnlyList<T>>(root, list), ct, []));

    // The whole market by indicator, one page at a time

    public Task<BrapiReply<BrapiScreenPage<BrapiScreenedStock>>> ScreenStocksAsync(BrapiScreen screen, CancellationToken ct) =>
        ScreenAsync<BrapiScreenedStock>("stocks/screener", [], "sector", screen, ct);

    public Task<BrapiReply<BrapiScreenPage<BrapiScreenedFund>>> ScreenFundsAsync(BrapiScreen screen, CancellationToken ct) =>
        ScreenFundsOfAsync("fii", screen, ct);

    public Task<BrapiReply<BrapiScreenPage<BrapiScreenedFund>>> ScreenFundsOfAsync(string assetType, BrapiScreen screen, CancellationToken ct) =>
        ScreenAsync<BrapiScreenedFund>("funds/screener", [("assetType", assetType)], "segment", screen, ct);

    private Task<BrapiReply<BrapiScreenPage<T>>> ScreenAsync<T>(string route, (string, string?)[] query, string sector, BrapiScreen screen,
        CancellationToken ct) =>
        GetAsync(route, [.. query, ("search", Text(screen.Search)), (sector, Text(screen.Sector)), ("sortBy", screen.SortBy),
            ("sortOrder", screen.Descending ? "desc" : "asc"), ("page", $"{screen.Page}"), ("limit", $"{screen.Limit}"),
            .. screen.Limits.Select(l => (l.Key, (string?)Uri.EscapeDataString(l.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))))],
            true, BrapiUse.Profile, root => new BrapiScreenPage<T>(Read<IReadOnlyList<T>>(root, "results"), Read<BrapiPagination>(root, "pagination")), ct);

    /// Down to the last level the provider opens. Only the code of the fund leaves: never a weight or an amount.
    /// Empty when the provider does not know the fund.
    public Task<BrapiReply<IReadOnlyList<BrapiFundComposition>>> FundHoldingsAsync(string symbol, int page, CancellationToken ct) =>
        GetAsync("funds/holdings", [("symbols", List([BrapiSymbols.ToBrapi(symbol)])), ("view", "lookthrough"), ("limit", "500"), ("page", $"{page}")],
            true, BrapiUse.Detail, root => Read<IReadOnlyList<BrapiFundComposition>>(root, "funds"), ct, []);

    /// The names of every bond, which the route of the prices needs.
    public Task<BrapiReply<IReadOnlyList<BrapiBondName>>> TreasuryListAsync(CancellationToken ct) =>
        PagesAsync<BrapiBondName>("treasury/list", "results", [], FundPage, true, BrapiUse.Detail, ct,
            root => root.TryGetProperty("pagination", out var page) && page.TryGetProperty("hasNextPage", out var next) && next.ValueKind == JsonValueKind.True);

    public Task<BrapiBatch<BrapiTreasury>> TreasuryAsync(IEnumerable<string> bonds, CancellationToken ct) =>
        // The names of the bonds are in lower case, unlike every ticker.
        InBatchesAsync(bonds, batch => GetAsync("treasury/indicators", [("symbols", List(batch).ToLowerInvariant())],
            true, BrapiUse.Detail, root => Read<IReadOnlyList<BrapiTreasury>>(root, "results"), ct, []));

    // News. The article belongs to the publisher: it is never asked for.

    /// The newest fifty of each batch. The day at each end is of Brasília and whole.
    public Task<BrapiBatch<BrapiNews>> NewsAsync(IEnumerable<string> tickers, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        InBatchesAsync(tickers, batch => NewsOfAsync("news", [("tickers", List(batch))], from, to, ct));

    public Task<BrapiReply<IReadOnlyList<BrapiNews>>> MarketNewsAsync(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        NewsOfAsync("news/market", [], from, to, ct);

    private Task<BrapiReply<IReadOnlyList<BrapiNews>>> NewsOfAsync(string route, (string, string?)[] query, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        GetAsync(route, [.. query, ("from", Day(from)), ("to", Day(to)), ("limit", "50"), ("includeArticle", "false")], true, BrapiUse.Detail,
            root => Read<IReadOnlyList<BrapiNews>>(root, "results"), ct, []);

    // Results calendar and owners of a company

    public Task<BrapiBatch<BrapiEarnings>> EarningsCalendarAsync(IEnumerable<string> symbols, DateOnly from, DateOnly to, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => PagesAsync<BrapiEarnings>("stocks/earnings-calendar", "results",
            [("symbols", List(batch)), ("from", Day(from)), ("to", Day(to))], CompanyPage, true, BrapiUse.Detail, ct,
            root => Read<BrapiCount>(root, "pagination").HasMore));

    /// One page of each company, newest first. Each row says whether its company has more.
    public Task<BrapiBatch<BrapiRow<BrapiInsiders>>> InsiderTransactionsAsync(IEnumerable<string> symbols, DateOnly from, DateOnly to, int page,
        CancellationToken ct) =>
        RowsAsync<BrapiInsiders>("stocks/insider-transactions", symbols,
            [("startDate", Day(from)), ("endDate", Day(to)), ("page", $"{page}"), ("limit", $"{CompanyPage}")], BrapiUse.Detail, ct);

    public Task<BrapiBatch<BrapiRow<BrapiShareholders>>> ShareholdersAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        RowsAsync<BrapiShareholders>("stocks/shareholders", symbols, [], BrapiUse.Detail, ct);

    // Options and futures. Without a session the provider answers its last one, which may differ between the chain and the analytics.

    public Task<BrapiReply<BrapiOptionExpirations>> OptionExpirationsAsync(string underlying, CancellationToken ct) =>
        OptionsAsync("options/expirations", underlying, [], new BrapiOptionExpirations(null, []), ct);

    public Task<BrapiReply<BrapiOptionChain>> OptionChainAsync(string underlying, DateOnly expiration, DateOnly? session, CancellationToken ct) =>
        OptionsAsync("options/chain", underlying, [("expirationDate", Day(expiration)), ("date", Day(session))], new BrapiOptionChain(null, null, []), ct);

    public Task<BrapiReply<BrapiOptionAnalytics>> OptionAnalyticsAsync(string underlying, DateOnly expiration, DateOnly? session, CancellationToken ct) =>
        OptionsAsync("options/analytics", underlying, [("expirationDate", Day(expiration)), ("date", Day(session)), ("limit", "500")],
            new BrapiOptionAnalytics(null, null, []), ct);

    private Task<BrapiReply<T>> OptionsAsync<T>(string route, string underlying, (string, string?)[] query, T none, CancellationToken ct) where T : class =>
        GetAsync(route, [("underlying", List([BrapiSymbols.ToBrapi(underlying)])), .. query], true, BrapiUse.Detail, root => root.Deserialize<T>(Json), ct, none);

    public Task<BrapiReply<IReadOnlyList<BrapiIvRank>>> IvRankAsync(string underlying, CancellationToken ct) =>
        GetAsync("options/iv-rank", [("underlying", List([BrapiSymbols.ToBrapi(underlying)]))], true, BrapiUse.Detail,
            root => Read<IReadOnlyList<BrapiIvRank>>(root, "results"), ct, []);

    /// The open contracts of an asset, as DI1 (nominal rate) or DAP (real rate).
    public Task<BrapiReply<BrapiTermStructure>> TermStructureAsync(string asset, CancellationToken ct) =>
        GetAsync("futures/term-structure", [("asset", Text(asset))], true, BrapiUse.Detail, root => root.Deserialize<BrapiTermStructure>(Json), ct,
            new(null, []));

    // Routes the provider does not count. All but the last are public and go without the key.

    /// Every page, or a failure: half a catalog must not pass for the whole.
    /// By symbol: the default order, by volume, moves rows between two pages while the exchange is open.
    public Task<BrapiReply<IReadOnlyList<BrapiTicker>>> TickersAsync(CancellationToken ct) =>
        PagesAsync<BrapiTicker>("tickers", "results", [("sortBy", "symbol"), ("sortOrder", "asc")], TickerPage, false, null, ct);

    public Task<BrapiReply<IReadOnlyList<BrapiRename>>> RenamesAsync(DateOnly? from, CancellationToken ct) =>
        GetAsync("tickers/renames", [("startDate", Day(from))], false, null,
            root => Read<IReadOnlyList<BrapiRename>>(root, "results"), ct);

    public Task<BrapiBatch<BrapiCoverage>> CoverageAsync(IEnumerable<string> symbols, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => GetAsync("tickers/coverage", [("symbols", List(batch))], false, null,
            root => Read<IReadOnlyList<BrapiCoverage>>(root, "results"), ct, []));

    public Task<BrapiReply<IReadOnlyList<BrapiHoliday>>> CalendarAsync(int year, CancellationToken ct) =>
        GetAsync("market/calendar", [("year", year.ToString(System.Globalization.CultureInfo.InvariantCulture))], false, null,
            root => Read<IReadOnlyList<BrapiHoliday>>(root, "results"), ct);

    public Task<BrapiReply<BrapiMarketStatus>> MarketStatusAsync(CancellationToken ct) =>
        GetAsync("market/status", [], false, null, root => root.Deserialize<BrapiMarketStatus>(Json), ct);

    public Task<BrapiReply<BrapiAccountUsage>> AccountUsageAsync(CancellationToken ct) =>
        GetAsync("user/usage", [], true, null, root => Read<BrapiAccountUsage>(root, "usage"), ct);

    private Task<BrapiBatch<BrapiRow<T>>> RowsAsync<T>(string route, IEnumerable<string> symbols, (string, string?)[] query,
        BrapiUse use, CancellationToken ct) =>
        InBatchesAsync(symbols, batch => GetAsync(route, [("symbols", List(batch)), .. query], true, use,
            root => Read<IReadOnlyList<BrapiRow<T>>>(root, "results"), ct, []));

    private async Task<BrapiReply<IReadOnlyList<T>>> PagesAsync<T>(string route, string list, (string, string?)[] query, int size,
        bool authorized, BrapiUse? use, CancellationToken ct, Func<JsonElement, bool>? more = null)
    {
        more ??= root => Read<BrapiPagination>(root, "pagination").HasNextPage;
        var rows = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var reply = await GetAsync(route, [.. query, ("page", $"{page}"), ("limit", $"{size}")], authorized, use,
                root => new Page<T>(Read<IReadOnlyList<T>>(root, list), more(root)), ct, new([], false));
            if (reply is not { Answered: true, Value: { } value }) return new(reply.Outcome, null, reply.Status);
            rows.AddRange(value.Rows);
            if (!value.More) return new(BrapiOutcome.Answered, rows, reply.Status);
        }
        logger?.LogWarning("Brapi {Route}: mais de {Pages} páginas.", route, MaxPages);
        return new(BrapiOutcome.Failed);
    }

    private sealed record Page<T>(IReadOnlyList<T> Rows, bool More);

    /// None is the answer when the provider knows nothing of what was asked, which it tells with a 404.
    /// A request with the key is repeated once, and counted again, after a 500, a 503 or the time limit.
    /// Without the key the resilience of the host already repeats it. Only the caller's cancellation throws.
    private async Task<BrapiReply<T>> GetAsync<T>(string route, (string Name, string? Value)[] query, bool authorized, BrapiUse? use,
        Func<JsonElement, T?> read, CancellationToken ct, T? none = default) where T : class
    {
        if (authorized && !Configured) return new(BrapiOutcome.NotSent);
        var url = Api + route + string.Concat(query.Where(q => q.Value is not null).Select((q, i) => $"{(i == 0 ? '?' : '&')}{q.Name}={q.Value}"));
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(Total);
        int? status = null;
        var tried = false;
        for (var last = !authorized; ; last = tried = true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            if (authorized) limit.CancelAfter(Attempt);
            try
            {
                using var response = await SendAsync(url, authorized, use, limit.Token);
                // The repetition may be the one with no room left: the first was still a failure.
                if (response is null) return new(tried ? BrapiOutcome.Failed : BrapiOutcome.NotSent, null, status);
                status = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.NotFound && none is not null) return new(BrapiOutcome.Answered, none, status);
                if (response.IsSuccessStatusCode)
                {
                    await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                    using var document = await JsonDocument.ParseAsync(body, cancellationToken: limit.Token);
                    return read(document.RootElement) is { } value ? new(BrapiOutcome.Answered, value, status) : Failed(route, status, "corpo vazio");
                }
                if (last || status is not (500 or 503)) return Failed(route, status, "recusa");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (last || total.IsCancellationRequested) return Failed(route, null, "tempo esgotado");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return Failed(route, status, ex.GetType().Name);
            }
        }

        // The route only: the symbols asked tell what someone holds.
        BrapiReply<T> Failed(string source, int? code, string kind)
        {
            logger?.LogWarning("Brapi {Route} falhou. {Status} {Kind}", source, code, kind);
            return new(BrapiOutcome.Failed, null, code);
        }
    }

    private static T Read<T>(JsonElement root, string name) where T : class =>
        root.GetProperty(name).Deserialize<T>(Json) ?? throw new JsonException($"{name} nulo");

    private static string List(string[] symbols) => string.Join(',', symbols.Select(Uri.EscapeDataString));

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : Uri.EscapeDataString(value.Trim());

    private static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
