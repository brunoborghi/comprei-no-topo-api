using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record ManagementMonth(string Month, decimal? ReturnPct, decimal? LinkedPct,
    string Quality, bool Provisional, int Instruments, int DeferredRdb,
    Dictionary<string, int> Estimates, Dictionary<string, int> Blockers,
    decimal? CommonPortfolioPct, decimal? CommonCdiPct, string LinkedQuality)
{
    [NeutralName] public int DeferredFixedIncome => DeferredRdb;
    // Marks backed by a document: a proof or a bank statement. They never lower the quality.
    public Dictionary<string, int> Evidence { get; init; } = [];
    /// The one of ReturnInput, for CommonCdiPct.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CdiState { get; init; }
}

/// The estimated rate of a month the observed series leaves empty. Reason is the gap of that series and
/// Estimates says what the rate assumes. It never enters the portfolio, a class or the risk.
public sealed record ManagementInstrumentMonth(string Month, decimal ReturnPct, string Quality, string Reason, List<string> Estimates);

/// Cumulative management return of one held instrument. A blocker leaves the rate empty.
public sealed record ManagementInstrument(string Key, decimal? LinkedPct, string LinkedQuality,
    string? From, int Months, Dictionary<string, int> Estimates, string? Blocker, string? BlockerMonth)
{
    // Marks backed by a document: a proof or a bank statement. They never lower the quality.
    public Dictionary<string, int> Evidence { get; init; } = [];
    public List<ManagementInstrumentMonth> EstimatedMonths { get; init; } = [];
}

/// Cumulative management return of an asset class. A blocked month is skipped, counted and
/// leaves the class partial: the chain resumes once both ends of a month are known again.
public sealed record ManagementClass(string Key, decimal? LinkedPct, string LinkedQuality, string? From,
    int Months, int BlockedMonths, Dictionary<string, int> Estimates, string? Blocker, string? BlockerMonth)
{
    // Marks backed by a document: a proof or a bank statement. They never lower the quality.
    public Dictionary<string, int> Evidence { get; init; } = [];
}

/// Separate analytical series. Neither fiscal projections nor observed portfolio returns consume it.
public sealed record ManagementScope(List<ManagementMonth> Months)
{
    // Scope describes Months only. Instruments covers every held position, RDB included.
    public List<ManagementInstrument> Instruments { get; init; } = [];
    public List<ManagementClass> Classes { get; init; } = [];
    public string Scope => "portfolio_ex_rdb";
    [NeutralName] public string NeutralScope => NeutralNames.Of(Scope);
    public bool ManagementOnly => true;

    // A proof found is not an approximation: it goes to Evidence, not to Estimates.
    internal static bool Documented(string? reason) => reason == "income_proof";

    internal static bool Deferred(string? key) =>
        string.Equals(key, "RDB", StringComparison.OrdinalIgnoreCase) ||
        key?.StartsWith("RDB-", StringComparison.OrdinalIgnoreCase) == true;

    private sealed class Bucket
    {
        public int Included, DeferredCount;
        public decimal? Balance = 0, Flow = 0, Weighted = 0, Income = 0;
        public Dictionary<string, int> Estimates { get; } = new();
        public Dictionary<string, int> Evidence { get; } = new();
        public Dictionary<string, int> Blockers { get; } = new();
        public bool EstimatedClose;
        public void Block(string reason) => Blockers[reason] = Blockers.GetValueOrDefault(reason) + 1;
        public void Estimate(string? reason)
        {
            if (reason == null) return;
            var counts = Documented(reason) ? Evidence : Estimates;
            counts[reason] = counts.GetValueOrDefault(reason) + 1;
        }
    }

    internal static ManagementScope Build(List<ReturnSeries> series, ReturnSeries portfolio,
        IReadOnlyList<PortfolioTransaction> rows, Dictionary<string, PortfolioAsset> positions,
        ConsolidationMarketContext? context, DividendsConsolidatedSummary income, DateOnly end)
    {
        var buckets = portfolio.Points.ToDictionary(p => p.Input.Month, _ => new Bucket());
        var keys = series.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphan = positions.Keys.Any(k => !Deferred(k) && !keys.Contains(k));
        var payments = new ManagementIncome(income, context, end);
        foreach (var instrument in series)
        {
            var key = instrument.Key;
            if (Deferred(key))
            {
                foreach (var p in instrument.Points) buckets[p.Input.Month].DeferredCount++;
                continue;
            }
            var closes = ManagementBalances.Resolve(instrument, rows, context, positions.GetValueOrDefault(key));
            // Fixed income that some month can only carry at cost has no rate of its own to add.
            // Leave the whole instrument out, as an RDB is: dropping single months would turn
            // its balance entering and leaving the scope into return.
            if (closes.Values.Any(c => c.Estimate == "ledger_cost") && PortfolioConstants.NormalizeAssetClass(
                    rows.FirstOrDefault(t => string.Equals(t.Ticker?.Trim(), key, StringComparison.OrdinalIgnoreCase))?.AssetClass) == "Renda Fixa")
            {
                foreach (var p in instrument.Points) buckets[p.Input.Month].DeferredCount++;
                continue;
            }
            foreach (var point in instrument.Points)
            {
                var input = point.Input;
                var b = buckets[input.Month];
                b.Included++;
                var close = closes[input.Month];
                var (amount, reason) = payments.Resolve(key, input);
                if (close.Balance is null or < 0) b.Block(input.Gap ?? "missing_close");
                if (amount == null) b.Block(reason ?? "income_coverage");
                if (input.Flow == null || input.WeightedFlow == null) b.Block("missing_flow");
                b.Balance += close.Balance;
                b.Income += amount;
                b.Flow += input.Flow;
                b.Weighted += input.WeightedFlow;
                b.EstimatedClose |= close.Estimate != null || input.Estimate != null;
                b.Estimate(close.Estimate);
                if (amount != null && reason != close.Estimate) b.Estimate(reason);
                if (input.Estimate != close.Estimate && input.Estimate != reason) b.Estimate(input.Estimate);
            }
        }

        // Aggregate amounts first. Individual Dietz denominators may be zero on disposal.
        var inputs = new List<ReturnInput>();
        var partialMonth = end.Day < DateTime.DaysInMonth(end.Year, end.Month)
            ? end.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) : null;
        Bucket? previous = null;
        foreach (var total in portfolio.Points)
        {
            var month = total.Input.Month;
            var b = buckets[month];
            if (orphan) b.Block("orphan_position");
            if (b.Included == 0) b.Block("empty_scope");
            if (previous?.EstimatedClose == true) b.Estimate("estimated_opening");
            if (month == partialMonth) b.Estimate("month_to_date");
            inputs.Add(new(month, b.Balance, null, b.Flow, b.Weighted, b.Income, total.Input.CdiPct,
                b.Blockers.Keys.FirstOrDefault(), "management", b.Estimates.Keys.FirstOrDefault())
            { CdiState = total.Input.CdiState });
            previous = b;
        }
        var aggregate = ObservedReturns.Link("management", "portfolio_ex_rdb", inputs);
        return new(aggregate.Points.Select(p =>
        {
            var b = buckets[p.Input.Month];
            if (p.Gap != null && b.Blockers.Count == 0) b.Block(p.Gap);
            return new ManagementMonth(p.Input.Month, p.ReturnPct, p.LinkedPct, p.Quality,
                p.Input.Month == partialMonth, b.Included, b.DeferredCount, b.Estimates, b.Blockers,
                p.CommonPortfolioPct, p.CommonCdiPct, p.LinkedQuality)
            { Evidence = b.Evidence, CdiState = p.Input.CdiState };
        }).ToList());
    }
}
