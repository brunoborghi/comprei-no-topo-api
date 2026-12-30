using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The statements of a company: four requests for each ticker and period, kept a day in this process and a week in the
/// shared store. When the provider does not answer the four, the stored one is served with its own date.
public sealed partial class BrapiFinancialsReader(BrapiClient client, BrapiCatalog catalog, IMemoryCache cache,
    ISharedMarketRepository? repository = null, ILogger<BrapiFinancialsReader>? logger = null) : IFinancialStatementsReader
{
    private const int Years = 10, Quarters = 12;
    private const string FinancialInstitution = "financial_institution", MissingInput = "missing_input";
    private static readonly TimeSpan Kept = TimeSpan.FromHours(24), Fresh = TimeSpan.FromDays(7), Retry = TimeSpan.FromMinutes(15);

    // One reader asks for a ticker while the others wait. Shared by the tickers, so that their number has a limit.
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1))];

    /// A share or a BDR. A code with 11 is a unit or a fund, and only the list of tickers tells which.
    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}([3-8]|3[1-59])$")]
    private static partial Regex Company();

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}3[1-59]$")]
    private static partial Regex Receipt();

    /// Report is null when there was nothing to show.
    private sealed record Entry(CvmFinancialsPayload? Report);

    public async Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct)
    {
        var symbol = BrapiSymbols.Canonical(ticker);
        var listed = (await catalog.ReadAsync(ct))?.Find(symbol);
        if (listed?.SubType is { } kind ? kind is not ("stock" or "unit" or "bdr") : !Company().IsMatch(symbol))
            return new SourceReading<CvmFinancialsPayload>(listed?.SubType is null ? ReadingReasons.NotAvailable : ReadingReasons.NotApplicable);

        var name = $"financials-{symbol}-{(period == StatementPeriod.Annual ? "annual" : "quarterly")}";
        if (!cache.TryGetValue(name, out Entry? entry))
        {
            var gate = _gates[(uint)name.GetHashCode(StringComparison.Ordinal) % _gates.Length];
            await gate.WaitAsync(ct);
            try
            {
                if (!cache.TryGetValue(name, out entry)) entry = await LoadAsync(name, symbol, period, listed, ct);
            }
            finally { gate.Release(); }
        }
        return entry?.Report is { } report ? Allowed(report) : new SourceReading<CvmFinancialsPayload>(ReadingReasons.NotAvailable);
    }

    private async Task<Entry> LoadAsync(string name, string symbol, StatementPeriod period, CatalogTicker? listed, CancellationToken ct)
    {
        var stored = await StoredAsync(name, ct);
        var age = DateTimeOffset.UtcNow - stored?.At;
        if (age < Fresh) return Keep(stored!.Value.Report, Fresh - age.Value < Kept ? Fresh - age.Value : Kept);
        if (await AskAsync(symbol, period, listed, ct) is not { } report) return Keep(stored?.Report, Retry);
        await SaveAsync(name, report);
        return Keep(report, Kept);

        Entry Keep(CvmFinancialsPayload? value, TimeSpan time) => cache.Store(name, new Entry(value), time);
    }

    /// Null unless the four routes answered and there is a statement: half a report must not be kept for a week.
    private async Task<CvmFinancialsPayload?> AskAsync(string symbol, StatementPeriod period, CatalogTicker? listed, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        // Two years more than what is shown: the latest period may not be filed yet.
        var from = DateOnly.FromDateTime(now.UtcDateTime).AddYears(-(period == StatementPeriod.Annual ? Years : Quarters / 4) - 2);
        var incomes = client.IncomeStatementsAsync([symbol], period, from, ct);
        var balances = client.BalanceSheetsAsync([symbol], period, from, ct);
        var flows = client.CashFlowsAsync([symbol], period, from, ct);
        var ratios = client.FinancialHistoryAsync([symbol], period, from, ct);
        await Task.WhenAll(incomes, balances, flows, ratios);
        var (income, balance, flow, ratio) = (await incomes, await balances, await flows, await ratios);
        var failed = income.Failed.Count + balance.Failed.Count + flow.Failed.Count + ratio.Failed.Count;
        if (failed > 0)
        {
            // Without the ticker, which tells what someone holds. The client already said which route and status.
            logger?.LogWarning("Demonstrações não atualizadas: {Failed} de 4 consultas sem resposta.", failed);
            return null;
        }
        var report = Report(symbol, period, listed, now, Data(income), Data(balance), Data(flow), Data(ratio));
        return report.Incomes.Count + report.Balances.Count > 0 ? report : null;

        static IReadOnlyList<T> Data<T>(BrapiBatch<BrapiRow<IReadOnlyList<T>>> batch) => batch.Rows.FirstOrDefault()?.Data ?? [];
    }

    private static CvmFinancialsPayload Report(string symbol, StatementPeriod period, CatalogTicker? listed, DateTimeOffset now,
        IReadOnlyList<BrapiIncomeStatement> income, IReadOnlyList<BrapiBalanceSheet> balance, IReadOnlyList<BrapiCashFlow> flow,
        IReadOnlyList<BrapiFinancialData> ratio)
    {
        var annual = period == StatementPeriod.Annual;
        var receipt = listed?.SubType is { } kind ? kind == "bdr" : Receipt().IsMatch(symbol);
        var dre = Periods(income, r => r.EndDate, annual);
        var sheets = Periods(balance, r => r.EndDate, annual);
        var latest = Periods(ratio, r => r.EndDate, annual).LastOrDefault();
        var r = latest.Row;

        // A bank has a chart of accounts of its own, without operating profit or loans. An insurer is known by its sector.
        var bank = !receipt && dre.LastOrDefault().Row is { Ebit: null } &&
            sheets.LastOrDefault().Row is { LoansAndFinancing: null, LongTermLoansAndFinancing: null };
        var financial = bank || r is { ReturnOnInvestedCapital: null, NetDebtToEbitda: null } &&
            (listed?.Sector?.StartsWith("Financ", StringComparison.OrdinalIgnoreCase) == true || listed?.SourceSector == "Finance");

        var reasons = new Dictionary<string, string>();
        if (financial) reasons["roicPct"] = reasons["netDebtToEbitda"] = FinancialInstitution;
        if (bank) reasons["currentLiquidity"] = reasons["ebitdaMarginPct"] = FinancialInstitution;
        var ratios = new CvmRatios(Pct(r?.ReturnOnEquity), financial ? null : Pct(r?.ReturnOnInvestedCapital), Pct(r?.ProfitMargins),
            bank ? null : Pct(r?.EbitdaMargins), financial ? null : Round(r?.NetDebtToEbitda),
            // What the provider gives for a bank is the whole of the assets over the whole of the liabilities.
            bank ? null : Round(r?.CurrentRatio),
            Growth("cagrRevenue5yPct", i => i.TotalRevenue), Growth("cagrNetIncome5yPct", i => i.NetIncome))
        { AsOf = r is null ? null : Day(latest.End) };

        // The provider does not say the currency of a statement filed abroad, and the contract is in reais.
        if (receipt) reasons["amounts"] = "currency_unverified";
        double? Bn(double? value) => receipt ? null : value / 1e9;

        return new(symbol, listed?.Name ?? symbol, null, "brapi", now.UtcDateTime.ToString("O"), ratios,
            [.. dre.Select(p => new CvmIncomeRow(p.End.Year, annual ? "Anual" : $"{(p.End.Month + 2) / 3}T{p.End:yy}", Bn(p.Row.TotalRevenue),
                Bn(p.Row.GrossProfit), Bn(p.Row.CleanEbitda), Bn(p.Row.Ebit), Bn(p.Row.NetIncome),
                p.Row.TotalRevenue > 0 ? Pct(p.Row.NetIncome / p.Row.TotalRevenue) : null)
            {
                EndDate = Day(p.End),
                FilingDate = Day(BrapiDay.Of(p.Row.FilingDate)),
                Consolidation = p.Row.ConsolidationType,
                EpsBrl = receipt || p.Row.BasicEarningsPerCommonShare is not { } eps ? null : Math.Round(eps, 6)
            })],
            [.. sheets.Select(p =>
            {
                var cash = bank ? p.Row.Cash : p.Row.Cash + p.Row.ShortTermInvestments;
                var debt = p.Row.LoansAndFinancing + p.Row.LongTermLoansAndFinancing;
                return new CvmBalanceRow(p.End.Year, Bn(p.Row.TotalAssets), Bn(cash), Bn(debt), Bn(debt - cash),
                    Bn(p.Row.ShareholdersEquity ?? p.Row.ControllerShareholdersEquity))
                { EndDate = Day(p.End), FilingDate = Day(BrapiDay.Of(p.Row.FilingDate)), Consolidation = p.Row.ConsolidationType };
            })],
            [.. Periods(flow, f => f.EndDate, annual).Select(p => new CvmCashFlowRow(p.End.Year, Bn(p.Row.OperatingCashFlow),
                Bn(p.Row.InvestmentCashFlow), Bn(p.Row.FinancingCashFlow), Bn(p.Row.FreeCashFlow))
            { EndDate = Day(p.End), FilingDate = Day(BrapiDay.Of(p.Row.FilingDate)), Consolidation = p.Row.ConsolidationType })], [])
        {
            Method = annual ? "annual.v1" : "quarterly.v1",
            FiscalYear = annual && dre.Count > 0 ? dre[^1].End.Year : null,
            Reasons = reasons,
            Period = annual ? "annual" : "quarterly",
            FetchedAt = now.UtcDateTime.ToString("O"),
            ReferenceDate = Day(dre.Count > 0 ? dre[^1].End : sheets.Count > 0 ? sheets[^1].End : null)
        };

        // Of the last six years, all of them positive.
        double? Growth(string key, Func<BrapiIncomeStatement, double?> field)
        {
            double? Fail(string why) { reasons[key] = why; return null; }
            var window = annual ? dre.TakeLast(6).ToArray() : [];
            if (window.Length < 6 || window[5].End.Year - window[0].End.Year != 5) return Fail("six_consecutive_years_required");
            var values = window.Select(p => field(p.Row)).ToArray();
            if (values.Any(v => v is null)) return Fail(MissingInput);
            if (values.Any(v => v <= 0)) return Fail("non_positive_series");
            return Math.Round((Math.Pow(values[5]!.Value / values[0]!.Value, 0.2) - 1) * 100, 2);
        }
    }

    /// Oldest first, one for each year or quarter, only the ones shown.
    private static List<(DateOnly End, T Row)> Periods<T>(IReadOnlyList<T> rows, Func<T, string?> end, bool annual) where T : class =>
        [.. rows.Select(row => (End: BrapiDay.Of(end(row)), Row: row)).Where(p => p.End is not null).Select(p => (End: p.End!.Value, p.Row))
            .OrderByDescending(p => p.End).DistinctBy(p => annual ? p.End.Year : p.End.Year * 4 + (p.End.Month - 1) / 3)
            .Take(annual ? Years : Quarters).Reverse()];

    private static double? Round(double? value) => value is { } n && double.IsFinite(n) ? Math.Round(n, 2) : null;

    private static double? Pct(double? fraction) => Round(fraction * 100);

    private static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// What was turned off or is under review is hidden on the way out, so that the stored report does not keep an old decision.
    private static CvmFinancialsPayload Allowed(CvmFinancialsPayload report)
    {
        var off = (Environment.GetEnvironmentVariable("DISABLED_FUNDAMENTALS") ?? "").Split(',', StringSplitOptions.TrimEntries);
        var reasons = new Dictionary<string, string>(report.Reasons ?? []);
        string? Hidden(string key) => off.Contains(key, StringComparer.OrdinalIgnoreCase) ? "disabled" :
            OfficialIndicators.Restricted(report.Ticker, key) ? "restricted" : null;
        double? Check(string key, double? value)
        {
            if (Hidden(key) is { } why)
            {
                reasons[key] = why;
                return null;
            }
            if (value is null) reasons.TryAdd(key, MissingInput);
            return value;
        }
        var r = report.Ratios;
        var ratios = new CvmRatios(Check("roePct", r.RoePct), Check("roicPct", r.RoicPct), Check("netMarginPct", r.NetMarginPct),
            Check("ebitdaMarginPct", r.EbitdaMarginPct), Check("netDebtToEbitda", r.NetDebtToEbitda), Check("currentLiquidity", r.CurrentLiquidity),
            Check("cagrRevenue5yPct", r.CagrRevenue5yPct), Check("cagrNetIncome5yPct", r.CagrNetIncome5yPct))
        { AsOf = r.AsOf };
        var incomes = report.Incomes;
        if (Hidden("lpa") is { } hidden)
        {
            reasons["epsBrl"] = hidden;
            incomes = [.. incomes.Select(i => i with { EpsBrl = null })];
        }
        return report with { Ratios = ratios, Incomes = incomes, Reasons = reasons };
    }

    /// Null when there is none or it cannot be read. Only the caller's cancellation throws.
    private async Task<(DateTimeOffset At, CvmFinancialsPayload Report)?> StoredAsync(string name, CancellationToken ct)
    {
        if (repository is not { IsConfigured: true }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await repository.GetSharedListAsync(name, limit.Token) is { Parts: [var part, ..] } list &&
                JsonSerializer.Deserialize<List<CvmFinancialsPayload>>(part) is [var report] ? (list.CollectedAt, report) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Demonstrações guardadas não lidas. {Kind}", ex.GetType().Name);
            return null;
        }
    }

    /// The caller may be gone. What was collected is worth keeping.
    private async Task SaveAsync(string name, CvmFinancialsPayload report)
    {
        if (repository is not { IsConfigured: true }) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await repository.SaveSharedListAsync(name, new(DateTimeOffset.UtcNow, [JsonSerializer.Serialize(new[] { report })]), limit.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Demonstrações não gravadas. {Kind}", ex.GetType().Name);
        }
    }
}
