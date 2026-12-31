using CompreiNoTopo.Infrastructure.Caching;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Intelligence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed partial class TreasuryPriceService(
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    DadosDeMercadoService dadosDeMercadoService,
    ISharedMarketRepository? sharedMarketRepository = null,
    ILogger<TreasuryPriceService>? logger = null,
    ISettings? settings = null) : ITreasuryPriceProvider, ITreasuryIndicatorReader
{
    private const string TreasuryApiUrl =
        "https://www.tesourodireto.com.br/json/br/com/b3/tesourodireto/service/api/treasurybondsinfo.json";
    private const string TesouroTransparenteCsvUrl =
        "https://www.tesourotransparente.gov.br/ckan/dataset/df56aa42-484a-4a59-8184-7676580c81e3/resource/796d2059-14e9-44e3-80c9-2d9e30b405c1/download/PrecoTaxaTesouroDireto.csv";
    private const string BcbSgsCdiDailyUrl =
        "https://api.bcb.gov.br/dados/serie/bcdata.sgs.12/dados?formato=json&dataInicial={0}&dataFinal={1}";
    private const string BcbSgsIpcaMonthlyUrl =
        "https://api.bcb.gov.br/dados/serie/bcdata.sgs.433/dados?formato=json&dataInicial=01/01/2018&dataFinal={0}";

    private const string BcbSgsPtaxDailyUrl =
        "https://api.bcb.gov.br/dados/serie/bcdata.sgs.1/dados?formato=json&dataInicial={0}&dataFinal={1}";
    private const string PtaxCacheKey = "bcb_sgs1_daily_ptax_v3";
    private static readonly SemaphoreSlim PtaxRefresh = new(1, 1);
    private static readonly SemaphoreSlim CdiRefresh = new(1, 1);

    public Task<IReadOnlyDictionary<DateOnly, double>> GetDailyPtaxSalesAsync(CancellationToken ct) =>
        ReadSgsAsync(PtaxCacheKey, BcbSgsPtaxDailyUrl, PtaxRefresh, ct);
    private const string TreasuryCacheKey = "treasury_secondary_pu_v3";
    private const string TreasuryHistoryCacheKey = "treasury_monthly_pu_history_v2";
    private const string TreasuryDailyCacheKey = "treasury_daily_pu_v1";
    private const string DailySource = "tesouro_transparente_ckan";
    private static readonly TimeSpan DailyStorageBudget = TimeSpan.FromSeconds(4);
    private readonly SemaphoreSlim _dailySave = new(1, 1);
    // A bond without a price in this window is not kept. One with coupons keeps only the window.
    private const int DailyHistoryDays = 370;
    private const string DailyCdiCacheKey = "bcb_sgs12_daily_cdi_v2";
    private const string MonthlyIpcaCacheKey = "bcb_sgs433_monthly_ipca_v1";

    [GeneratedRegex(@"20(\d{2})")]
    private static partial Regex YearRegex();

    public Task<IReadOnlyDictionary<string, double>> GetSecondaryMarketUnitPricesAsync(CancellationToken ct) =>
        ReadUnitPricesAsync(publishSnapshot: true, ct);

    public Task<IReadOnlyDictionary<string, double>> ReadRedemptionPricesAsync(CancellationToken ct) =>
        ReadUnitPricesAsync(publishSnapshot: false, ct);

    private async Task<IReadOnlyDictionary<string, double>> ReadUnitPricesAsync(bool publishSnapshot, CancellationToken ct)
    {
        // A collection running in compatibility mode shares a process with the
        // interactive reader. It must not silently suppress the latter's refresh.
        var cacheKey = publishSnapshot ? TreasuryCacheKey : TreasuryCacheKey + ":indicators";
        if (cache.TryGetValue(cacheKey, out Dictionary<string, double>? cached) && cached is not null && cached.Count > 0)
        {
            return cached;
        }

        // 1) Try shared Firestore snapshot if fresh (< 12h). An older one is kept for when
        // the official sources do not answer: a price of a few days ago beats no price.
        Dictionary<string, double>? lastKnown = null;
        if (sharedMarketRepository is { IsConfigured: true })
        {
            try
            {
                var snap = await sharedMarketRepository.GetSnapshotAsync("treasury", ct);
                if (snap is not null &&
                    DateTimeOffset.TryParse(snap.UpdatedAt, out var updatedAt) &&
                    DateTimeOffset.UtcNow - updatedAt < TimeSpan.FromDays(7) &&
                    snap.Summary.GetValueOrDefault("basis")?.ToString() == "redemption.v1" &&
                    snap.Summary.TryGetValue("unitPrices", out var rawPrices) &&
                    rawPrices is Dictionary<string, object> priceObjMap &&
                    priceObjMap.Count > 0)
                {
                    var fromSnap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (k, v) in priceObjMap)
                    {
                        if (TryConvertDouble(v, out var d) && d > 0)
                        {
                            fromSnap[k] = d;
                        }
                    }

                    if (fromSnap.Count > 0 && DateTimeOffset.UtcNow - updatedAt < TimeSpan.FromHours(12))
                    {
                        cache.Store(cacheKey, fromSnap, TimeSpan.FromHours(6));
                        return fromSnap;
                    }
                    if (fromSnap.Count > 0) lastKnown = fromSnap;
                }
            }
            catch
            {
                // Continue to upstream fetch
            }
        }

        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        // 2) Primary comprehensive source: Tesouro Transparente CKAN CSV (includes redemption-only bonds like IPCA+ 2045)
        try
        {
            var client = httpClientFactory.CreateClient("MarketUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, TesouroTransparenteCsvUrl);
            req.Headers.Accept.ParseAdd("text/csv, */*");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(stream);
                var collected = publishSnapshot ? new DailyPuCollector(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-DailyHistoryDays)) : null;
                var (csvPrices, csvHistory) = ParseTesouroTransparenteCsvWithHistory(reader, collected);
                foreach (var (k, v) in csvPrices)
                {
                    map[k] = v;
                }
                if (publishSnapshot && csvHistory.Count > 0)
                {
                    cache.Store(TreasuryHistoryCacheKey, csvHistory, TimeSpan.FromHours(6));
                }
                if (collected?.Build() is { Count: > 0 } daily)
                {
                    cache.Store(TreasuryDailyCacheKey, new ConcurrentDictionary<string, IReadOnlyDictionary<DateOnly, double>>(daily), TimeSpan.FromHours(6));
                    await SaveDailyAsync(daily, ct);
                }
            }
        }
        catch
        {
            // Graceful fallback to Tesouro Direto JSON
        }

        // 3) Complementary intraday source: Tesouro Direto active trading JSON
        try
        {
            var client = httpClientFactory.CreateClient("MarketUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var req = new HttpRequestMessage(HttpMethod.Get, TreasuryApiUrl);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await client.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.TryGetProperty("response", out var responseEl) &&
                    responseEl.TryGetProperty("TrsrBdTradgList", out var listEl) &&
                    listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listEl.EnumerateArray())
                    {
                        if (!item.TryGetProperty("TrsrBd", out var bd)) continue;
                        var name = bd.TryGetProperty("nm", out var nmEl) ? nmEl.GetString() ?? string.Empty : string.Empty;
                        var redVal = bd.TryGetProperty("untrRedVal", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetDouble() : 0.0;
                        var pu = redVal;
                        if (string.IsNullOrWhiteSpace(name) || pu <= 0) continue;

                        foreach (var alias in BuildTickerAliases(name))
                        {
                            map[alias] = Math.Round(pu, 2);
                        }
                    }
                }
            }
        }
        catch
        {
            // Graceful fallback when Tesouro Direto endpoint is unreachable
        }

        if (map.Count == 0 && lastKnown != null)
        {
            logger?.LogWarning("Treasury prices: official sources did not answer, using the last saved snapshot");
            cache.Store(cacheKey, lastKnown, TimeSpan.FromMinutes(10));
            return lastKnown;
        }

        cache.Store(cacheKey, map, map.Count > 0 ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(10));

        if (publishSnapshot && map.Count > 0 && sharedMarketRepository is { IsConfigured: true })
        {
            try
            {
                var summaryObj = map.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.OrdinalIgnoreCase);
                var summary = new Dictionary<string, object?> { ["basis"] = "redemption.v1", ["unitPrices"] = summaryObj };
                await sharedMarketRepository.SaveSnapshotAsync(
                    new SharedMarketSnapshot(
                        SnapshotKey: "treasury",
                        Source: "tesouro_transparente_ckan",
                        Summary: summary,
                        RecordCount: map.Count,
                        UpdatedBy: "system",
                        UpdatedAt: DateTimeOffset.UtcNow.ToString("O")),
                    ct);
            }
            catch
            {
                // Non-fatal persistence failure
            }
        }

        return map;
    }

    public async Task<(double CdiAnnualPct, double IpcaAnnualPct)> GetReferenceRatesAsync(CancellationToken ct)
    {
        var fallback = FallbackRates.Read(settings);
        try
        {
            var macro = await dadosDeMercadoService.GetMacroAsync(ct);
            var cdi = macro.CurrentRates.CdiPct > 0 ? macro.CurrentRates.CdiPct.Value : fallback.CdiAnnualPct;
            var ipca = macro.CurrentRates.Ipca12mPct > 0 ? macro.CurrentRates.Ipca12mPct.Value : fallback.IpcaAnnualPct;
            return (cdi, ipca);
        }
        catch
        {
            return fallback;
        }
    }

    public Task<IReadOnlyDictionary<DateOnly, double>> GetHistoricalDailyCdiPctAsync(CancellationToken ct) =>
        ReadSgsAsync(DailyCdiCacheKey, BcbSgsCdiDailyUrl, CdiRefresh, ct);

    private async Task<IReadOnlyDictionary<DateOnly, double>> ReadSgsAsync(
        string key, string template, SemaphoreSlim gate, CancellationToken ct)
    {
        // The two series refresh independently across scoped service instances.
        await gate.WaitAsync(ct);
        try
        {
            var previous = cache.Get<IReadOnlyDictionary<DateOnly, double>>(key);
            if (previous is not null && cache.Get<bool>(key + ".fresh")) return previous;

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var origin = new DateOnly(2018, 1, 1);
            // Replay a week to include late publications and recent corrections.
            var start = previous is { Count: > 0 } ? previous.Keys.Max().AddDays(-7) : origin;
            if (start < origin) start = origin;
            var url = string.Format(CultureInfo.InvariantCulture, template,
                start.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var client = httpClientFactory.CreateClient("MarketUpstream");
                var json = await client.GetStringAsync(url, timeout.Token);
                var updates = ParseBcbDailySeries(json)
                    .Where(p => p.Key >= start && p.Key <= today &&
                        double.IsFinite(p.Value) && (key != PtaxCacheKey || p.Value > 0))
                    .ToArray();
                ct.ThrowIfCancellationRequested();
                if (updates.Length > 0)
                {
                    var merged = previous is null
                        ? new Dictionary<DateOnly, double>()
                        : new Dictionary<DateOnly, double>(previous);
                    foreach (var (day, value) in updates) merged[day] = value;
                    var snapshot = merged.AsReadOnly();
                    cache.Store(key, snapshot);
                    cache.Store(key + ".fresh", true, TimeSpan.FromHours(1));
                    return snapshot;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                or JsonException or InvalidOperationException or IOException)
            {
                // A transport timeout can use the previous snapshot. Caller cancellation cannot.
            }

            ct.ThrowIfCancellationRequested();
            var fallback = previous ?? new Dictionary<DateOnly, double>().AsReadOnly();
            cache.Store(key, fallback);
            cache.Store(key + ".fresh", true, TimeSpan.FromMinutes(5));
            return fallback;
        }
        finally
        {
            gate.Release();
        }
    }
    public async Task<IReadOnlyDictionary<(int Year, int Month), double>> GetHistoricalMonthlyIpcaPctAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(MonthlyIpcaCacheKey, out Dictionary<(int Year, int Month), double>? cached) && cached is not null && cached.Count > 0)
        {
            return cached;
        }

        try
        {
            var todayStr = DateTime.UtcNow.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            var url = string.Format(CultureInfo.InvariantCulture, BcbSgsIpcaMonthlyUrl, todayStr);
            var client = httpClientFactory.CreateClient("MarketUpstream");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await client.GetAsync(url, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                var parsed = ParseBcbMonthlySeries(json);
                if (parsed.Count > 0)
                {
                    cache.Store(MonthlyIpcaCacheKey, parsed, TimeSpan.FromHours(12));
                    return parsed;
                }
            }
        }
        catch
        {
            // Fallback gracefully to reference annual IPCA
        }

        return new Dictionary<(int Year, int Month), double>();
    }

    public async Task<IReadOnlyDictionary<string, double>> GetHistoricalMonthlyPtaxUsdBrlAsync(CancellationToken ct)
    {
        var daily = await GetDailyPtaxSalesAsync(ct);
        return daily.GroupBy(p => p.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .ToDictionary(g => g.Key, g => g.MaxBy(p => p.Key).Value, StringComparer.Ordinal);
    }
    /// <summary>Keeps the value of the latest dated entry of each month (`yyyy-MM`).</summary>
    public static Dictionary<string, double> ParseBcbMonthlyLastValueSeries(string json)
    {
        var lastByMonth = new Dictionary<string, (DateOnly Date, double Value)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, double>(StringComparer.Ordinal);

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var dateRaw = item.TryGetProperty("data", out var dEl) ? dEl.GetString() : null;
            var valRaw = item.TryGetProperty("valor", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dateRaw) || string.IsNullOrWhiteSpace(valRaw)) continue;
            if (!DateOnly.TryParseExact(dateRaw.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            if (!double.TryParse(valRaw.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0) continue;

            var ym = $"{date.Year:D4}-{date.Month:D2}";
            if (!lastByMonth.TryGetValue(ym, out var existing) || date >= existing.Date)
            {
                lastByMonth[ym] = (date, val);
            }
        }

        return lastByMonth.ToDictionary(kv => kv.Key, kv => kv.Value.Value, StringComparer.Ordinal);
    }

    public static Dictionary<DateOnly, double> ParseBcbDailySeries(string json)
    {
        var map = new Dictionary<DateOnly, double>();
        if (string.IsNullOrWhiteSpace(json)) return map;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var dateRaw = item.TryGetProperty("data", out var dEl) ? dEl.GetString() : null;
            var valRaw = item.TryGetProperty("valor", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dateRaw) || string.IsNullOrWhiteSpace(valRaw)) continue;

            if (DateOnly.TryParseExact(dateRaw.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                double.TryParse(valRaw.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
                val >= 0)
            {
                map[date] = val;
            }
        }

        return map;
    }

    public static Dictionary<(int Year, int Month), double> ParseBcbMonthlySeries(string json)
    {
        var map = new Dictionary<(int Year, int Month), double>();
        if (string.IsNullOrWhiteSpace(json)) return map;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var dateRaw = item.TryGetProperty("data", out var dEl) ? dEl.GetString() : null;
            var valRaw = item.TryGetProperty("valor", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dateRaw) || string.IsNullOrWhiteSpace(valRaw)) continue;

            if (DateOnly.TryParseExact(dateRaw.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                double.TryParse(valRaw.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                map[(date.Year, date.Month)] = val;
            }
        }

        return map;
    }

    /// <summary>
    /// Streams Tesouro Transparente CKAN CSV (`Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha`)
    /// keeping only the latest `Data Base` per bond/maturity to keep memory footprint minimal.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetHistoricalMonthlyTreasuryPuAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(TreasuryHistoryCacheKey, out Dictionary<string, IReadOnlyDictionary<string, double>>? cached) &&
            cached is not null && cached.Count > 0)
        {
            return cached;
        }

        // Ensure CSV is fetched and parsed (which populates TreasuryHistoryCacheKey)
        await GetSecondaryMarketUnitPricesAsync(ct);

        if (cache.TryGetValue(TreasuryHistoryCacheKey, out cached) && cached is not null)
        {
            return cached;
        }

        return new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> GetDailyTreasuryPuAsync(
        IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        // A due price read brings the history with it. The file is never downloaded only for this.
        await GetSecondaryMarketUnitPricesAsync(ct);
        var known = cache.Get<ConcurrentDictionary<string, IReadOnlyDictionary<DateOnly, double>>>(TreasuryDailyCacheKey)
            ?? cache.Store(TreasuryDailyCacheKey, new ConcurrentDictionary<string, IReadOnlyDictionary<DateOnly, double>>(), TimeSpan.FromHours(6));
        var symbols = tickers.Distinct().Select(t => (Ticker: t, Symbol: DailySymbol(t))).Where(t => t.Symbol != null).ToArray();
        var missing = symbols.Select(t => t.Symbol!).Distinct().Where(s => !known.ContainsKey(s)).ToArray();
        if (missing.Length > 0 && sharedMarketRepository is { IsConfigured: true })
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(DailyStorageBudget);
                // A bond without a document is asked for again next time.
                foreach (var (symbol, stored) in await sharedMarketRepository.GetDailyClosesAsync(missing, budget.Token))
                    if (stored.Currency == "BRL") known[symbol] = stored.Closes;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(ex, "Treasury daily prices: the saved history could not be read");
            }
        }
        var result = new Dictionary<string, IReadOnlyDictionary<DateOnly, double>>(StringComparer.Ordinal);
        foreach (var (ticker, symbol) in symbols)
            if (known.TryGetValue(symbol!, out var closes) && closes.Count > 0) result[ticker] = closes;
        return result;
    }

    // Writes only the documents the file changed. What does not fit in the time is left for the next refresh.
    private async Task SaveDailyAsync(IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>> daily, CancellationToken ct)
    {
        // Two reads that found the cache empty bring the same file: one of them saves it.
        if (sharedMarketRepository is not { IsConfigured: true } || !await _dailySave.WaitAsync(0, ct)) return;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(DailyStorageBudget);
            var stored = await sharedMarketRepository.GetDailyClosesAsync([.. daily.Keys], budget.Token);
            var changed = daily.Where(d => !SameCloses(stored.GetValueOrDefault(d.Key), d.Value))
                .Select(d => new DailyCloses(d.Key, "BRL", DailySource, d.Value)).ToArray();
            await sharedMarketRepository.SaveDailyClosesAsync(changed, budget.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Treasury daily prices: the history was not saved");
        }
        finally
        {
            _dailySave.Release();
        }
    }

    private static bool SameCloses(DailyCloses? stored, IReadOnlyDictionary<DateOnly, double> fresh)
    {
        // Nothing to withdraw from a ticker that never had a document.
        if (fresh.Count == 0) return stored is null || stored.Closes.Count == 0;
        if (stored is not { Currency: "BRL", Source: DailySource }) return false;
        // The window of a bond with coupons moves every day: only losing its oldest days is not a change.
        var from = fresh.Keys.Min();
        return stored.Closes.Keys.Count(d => d >= from) == fresh.Count &&
            fresh.All(p => stored.Closes.TryGetValue(p.Key, out var pu) && pu == p.Value);
    }

    // One name for each kind BuildTickerAliases knows.
    private static readonly string[] BondKinds = ["Tesouro IPCA+", "Tesouro IPCA+ com Juros Semestrais", "Tesouro Selic", "Tesouro Prefixado",
        "Tesouro Prefixado com Juros Semestrais", "Tesouro Renda+", "Tesouro Educa+"];

    /// The bond has one document, under the first of its tickers (TESOURO-IPCA45). Null when the ticker is of no bond.
    internal static string? DailySymbol(string ticker) =>
        !ticker.StartsWith("TESOURO-", StringComparison.Ordinal) ? null
            : BondKinds.Select(kind => BuildTickerAliases($"{kind} 20{ticker[^2..]}").ToArray())
                .FirstOrDefault(aliases => aliases.Contains(ticker, StringComparer.Ordinal))?[0];

    internal sealed class DailyPuCollector(DateOnly from)
    {
        private readonly Dictionary<string, Dictionary<string, Dictionary<DateOnly, double>>> _bondsBySymbol = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<DateOnly, double>> _prices = new(StringComparer.Ordinal);

        public void Add(string bond, DateOnly day, double pu)
        {
            if (!_prices.TryGetValue(bond, out var series))
            {
                _prices[bond] = series = [];
                if (BuildTickerAliases(bond).FirstOrDefault() is { } symbol)
                    (_bondsBySymbol.TryGetValue(symbol, out var bonds) ? bonds : _bondsBySymbol[symbol] = [])[bond] = series;
            }
            if (pu > 0 && (day >= from || !bond.Contains("Juros Semestrais", StringComparison.OrdinalIgnoreCase))) series[day] = pu;
        }

        /// The ticker has the year of the maturity and no day: when two bonds of the file share it, it has no price.
        /// It is still listed, empty, to withdraw what was saved when only one of them existed.
        public Dictionary<string, IReadOnlyDictionary<DateOnly, double>> Build()
        {
            var result = new Dictionary<string, IReadOnlyDictionary<DateOnly, double>>(StringComparer.Ordinal);
            foreach (var (symbol, bonds) in _bondsBySymbol)
                if (bonds.Count > 1) result[symbol] = new Dictionary<DateOnly, double>();
                else if (bonds.Values.Single() is var series && series.Keys.Any(d => d >= from)) result[symbol] = series;
            return result;
        }
    }

    public static Dictionary<string, double> ParseTesouroTransparenteCsv(TextReader reader) =>
        ParseTesouroTransparenteCsvWithHistory(reader).LatestPrices;

    public static (Dictionary<string, double> LatestPrices, Dictionary<string, IReadOnlyDictionary<string, double>> MonthlyHistory)
        ParseTesouroTransparenteCsvWithHistory(TextReader reader) => ParseTesouroTransparenteCsvWithHistory(reader, null);

    internal static (Dictionary<string, double> LatestPrices, Dictionary<string, IReadOnlyDictionary<string, double>> MonthlyHistory)
        ParseTesouroTransparenteCsvWithHistory(TextReader reader, DailyPuCollector? daily)
    {
        var latestByBond = new Dictionary<string, (DateOnly BaseDate, double Pu)>(StringComparer.OrdinalIgnoreCase);
        var monthlyByBond = new Dictionary<string, Dictionary<string, (DateOnly BaseDate, double Pu)>>(StringComparer.OrdinalIgnoreCase);
        var headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
        {
            return (
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase));
        }

        var sep = headerLine.Contains(';') ? ';' : ',';
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(sep);
            if (parts.Length < 8) continue;

            var bondType = parts[0].Trim();
            var maturityRaw = parts[1].Trim();
            var baseDateRaw = parts[2].Trim();

            if (!DateOnly.TryParseExact(baseDateRaw, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var baseDate))
                continue;

            var puVenda = ParsePtBrDouble(parts[6]);
            if (!DateOnly.TryParseExact(maturityRaw, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var maturity)) continue;
            var pu = baseDate >= maturity ? 0 : puVenda;

            var roundedPu = Math.Round(pu, 2);
            var key = $"{bondType} {maturityRaw}";
            if (!latestByBond.TryGetValue(key, out var existing) || baseDate >= existing.BaseDate)
            {
                latestByBond[key] = (baseDate, roundedPu);
            }

            daily?.Add(key, baseDate, roundedPu);
            if (pu <= 0) continue;
            if (!monthlyByBond.TryGetValue(key, out var monthMap))
            {
                monthMap = new Dictionary<string, (DateOnly BaseDate, double Pu)>(StringComparer.Ordinal);
                monthlyByBond[key] = monthMap;
            }
            var ym = $"{baseDate.Year:D4}-{baseDate.Month:D2}";
            if (!monthMap.TryGetValue(ym, out var existingMonth) || baseDate >= existingMonth.BaseDate)
            {
                monthMap[ym] = (baseDate, roundedPu);
            }
        }

        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var historyResult = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (bondDescriptor, (_, pu)) in latestByBond)
        {
            if (pu <= 0) continue;
            IReadOnlyDictionary<string, double>? bondMonthSeries = null;
            if (monthlyByBond.TryGetValue(bondDescriptor, out var mm))
            {
                bondMonthSeries = mm.ToDictionary(kv => kv.Key, kv => kv.Value.Pu, StringComparer.Ordinal);
            }

            foreach (var alias in BuildTickerAliases(bondDescriptor))
            {
                result[alias] = pu;
                if (bondMonthSeries is not null)
                {
                    historyResult[alias] = bondMonthSeries;
                }
            }
        }

        return (result, historyResult);
    }

    public static IEnumerable<string> BuildTickerAliases(string bondName)
    {
        var lower = bondName.Trim().ToLowerInvariant();
        var yearMatch = YearRegex().Match(lower);
        if (!yearMatch.Success) yield break;

        var yy = yearMatch.Groups[1].Value;
        var yyyy = $"20{yy}";
        var hasJuros = lower.Contains("juros semestrais");

        if (lower.Contains("ipca") && !hasJuros)
        {
            yield return $"TESOURO-IPCA{yy}";
            yield return $"TESOURO-IPCA{yyyy}";
            yield return $"TESOURO-IPCA-{yy}";
            yield return $"TESOURO-IPCA-{yyyy}";
        }
        else if (lower.Contains("ipca") && hasJuros)
        {
            yield return $"TESOURO-IPCAJS{yy}";
            yield return $"TESOURO-IPCA-JS{yy}";
            yield return $"TESOURO-IPCAJS{yyyy}";
        }
        else if (lower.Contains("selic"))
        {
            yield return $"TESOURO-SELIC{yy}";
            yield return $"TESOURO-SELIC{yyyy}";
            yield return $"TESOURO-SELIC-{yy}";
            yield return $"TESOURO-SELIC-{yyyy}";
        }
        else if (lower.Contains("prefixado") && !hasJuros)
        {
            yield return $"TESOURO-PRE{yy}";
            yield return $"TESOURO-PRE{yyyy}";
            yield return $"TESOURO-PRE-{yy}";
            yield return $"TESOURO-PRE-{yyyy}";
        }
        else if (lower.Contains("prefixado") && hasJuros)
        {
            yield return $"TESOURO-PREJS{yy}";
            yield return $"TESOURO-PRE-JS{yy}";
        }
        else if (lower.Contains("renda+"))
        {
            yield return $"TESOURO-RENDA{yy}";
            yield return $"TESOURO-RENDA{yyyy}";
        }
        else if (lower.Contains("educa+"))
        {
            yield return $"TESOURO-EDUCA{yy}";
            yield return $"TESOURO-EDUCA{yyyy}";
        }
    }

    private static double ParsePtBrDouble(string raw)
    {
        var clean = raw.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(clean)) return 0;
        if (clean.Contains(','))
        {
            clean = clean.Replace(".", "").Replace(',', '.');
        }
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static bool TryConvertDouble(object? v, out double result)
    {
        switch (v)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case long l: result = l; return true;
            case int i: result = i; return true;
            case decimal m: result = (double)m; return true;
            default: result = 0; return false;
        }
    }
}
