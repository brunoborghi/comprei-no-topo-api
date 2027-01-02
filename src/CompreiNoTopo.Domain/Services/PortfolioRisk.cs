using System.Globalization;
using System.Text.Json.Serialization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record RiskMetric(double? Value, int N, string? Reason = null, string? Estimate = null)
{
    /// How many of the N months are estimated. Only where confirmed and estimated months are in the same sample.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EstimatedN { get; init; }
    [NeutralName, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NeutralEstimate => Estimate == null ? null : NeutralNames.Of(Estimate);
}
public sealed record RiskRow(string Scope, string Key, RiskMetric Volatility, RiskMetric Sharpe, RiskMetric Beta);
public sealed record RiskPair(string Scope, string Left, string Right, RiskMetric Correlation);
public sealed record RateExposure(string Key, string? Indexer, string? Maturity, double Balance,
    double? Duration = null, string? Vertex = null, string? Source = null)
{
    public double? Impact200Bp => Duration is >= 0 and <= 100 && !string.IsNullOrWhiteSpace(Source)
        ? -0.02 * Duration * Balance : null;
}
public sealed record RiskReport(string Revision, string From, string Through, int Minimum, string Source,
    string? BenchmarkSource, RiskRow Portfolio, List<RiskRow> Rows, List<RiskPair> Pairs,
    List<RateExposure> Rates, int OmittedInstruments);
public sealed record MonthlyIbov(string Source, IReadOnlyDictionary<string, decimal> ReturnsPct);

public sealed record DurationObservation(string Ticker, string Indexer, string Maturity, string AsOf,
    double ModifiedYears, string Vertex, string Source);
public sealed record RiskInputs(MonthlyIbov? Ibov, List<DurationObservation>? Durations)
{
    public RateExposure Exposure(PortfolioAsset asset)
    {
        var indexer = asset.YieldCurve?.Benchmark ?? asset.YieldCurve?.CurveType;
        var rate = new RateExposure(asset.Ticker, indexer, asset.Pricing?.Maturity, asset.BalanceBrl);
        if (asset.Pricing is not { Reason: null, Maturity: not null } basis ||
            string.IsNullOrWhiteSpace(indexer) || asset.CustomProductId != null ||
            !DateOnly.TryParseExact(basis.AsOf, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
            !DateOnly.TryParseExact(basis.Maturity, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var maturity) ||
            maturity <= day) return rate;
        var matches = Durations?.Where(d => d != null && d.Ticker == asset.Ticker && d.Indexer == indexer &&
            d.Maturity == basis.Maturity && d.AsOf == basis.AsOf).Take(2).ToArray();
        if (matches is not [var observation] || observation.ModifiedYears is not (>= 0 and <= 100) ||
            string.IsNullOrWhiteSpace(observation.Source) || string.IsNullOrWhiteSpace(observation.Vertex)) return rate;
        return rate with { Duration = observation.ModifiedYears, Vertex = observation.Vertex, Source = observation.Source };
    }
}

public static class PortfolioRisk
{
    public const int Window = 36, Minimum = 12;
    /// Instruments in the correlation matrix, which grows with the square of this number. A row does not.
    public const int InstrumentLimit = 20;
    private sealed record Sample(string Scope, string Key, decimal?[] Values, decimal?[] Cdi);

    public static PortfolioSnapshot Attach(PortfolioSnapshot snapshot, RiskInputs? inputs = null, bool enabled = true)
    {
        if (!enabled || snapshot.ConsolidatedSummary?.Returns is not { } report ||
            snapshot.Coverage is { Status: not "current" }) return snapshot with { Risk = null };
        inputs ??= new(null, null);
        var rates = snapshot.Assets.Where(a => a.AssetClass is "Renda Fixa" or "Tesouro")
            .Where(a => a.BalanceBrl > 0 && double.IsFinite(a.BalanceBrl))
            .Select(inputs.Exposure).ToList();
        return snapshot with { Risk = Build(report, rates, inputs.Ibov) };
    }

    public static RiskReport? Build(ReturnReport report, List<RateExposure> rates, MonthlyIbov? ibov = null)
    {
        if (report.Method != "modified_dietz_monthly" || report.QualityVersion < 1 ||
            string.IsNullOrWhiteSpace(report.Revision) ||
            !DateOnly.TryParseExact(report.Through, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            end.Year < 5) return null;
        var last = new DateOnly(end.Year, end.Month, 1);
        if (end.Day != DateTime.DaysInMonth(end.Year, end.Month)) last = last.AddMonths(-1);
        var months = Enumerable.Range(1 - Window, Window).Select(i => last.AddMonths(i).ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToArray();
        var index = months.Select((m, i) => (m, i)).ToDictionary(x => x.m, x => x.i);
        var benchmark = new decimal?[Window];
        if (ibov?.ReturnsPct != null && !string.IsNullOrWhiteSpace(ibov.Source))
            for (int i = 0; i < Window; i++)
                if (ibov.ReturnsPct.TryGetValue(months[i], out var pct) && pct >= -100 && pct <= 1000000) benchmark[i] = pct;

        Sample Read(ReturnSeries series)
        {
            var values = new decimal?[Window];
            var cdi = new decimal?[Window];
            var seen = new bool[Window];
            // A verified close cannot certify a return based on an estimated opening.
            var estimated = series.Points.Where(p => p.Input.Estimate != null).Select(p => p.Input.Month).ToHashSet();
            var opening = last.AddMonths(-Window).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            foreach (var p in series.Points)
            {
                if (!index.TryGetValue(p.Input.Month, out int i)) continue;
                if (seen[i]) { values[i] = cdi[i] = null; continue; }
                seen[i] = true;
                if (estimated.Contains(i == 0 ? opening : months[i - 1]) || p.Quality != "verified" || p.Gap != null || p.Input.Gap != null || string.IsNullOrWhiteSpace(p.Input.Source)) continue;
                values[i] = p.ReturnPct;
                cdi[i] = Published(p.Input);
            }
            return new(series.Scope, series.Key, values, cdi);
        }
        var management = (report.ManagementScope?.Instruments ?? [])
            .ToDictionary(i => i.Key, i => i.EstimatedMonths, StringComparer.OrdinalIgnoreCase);
        // The confirmed months and, in the others, the rate shown for the instrument: the one the observed series calls
        // estimated or the published estimate. A month at cost and a closed position have none, and a contract valued on its
        // curve keeps the confirmed ones alone.
        RiskRow InstrumentRow(ReturnSeries series, Sample confirmed)
        {
            var row = Row(confirmed);
            if (!management.TryGetValue(series.Key, out var months) || months.Count == 0 && !series.Points.Any(p =>
                p.ReturnPct != null && p.Input.Estimate is not (null or "curve" or "asset_curve" or "estimated_ipca"))) return row;
            var values = (decimal?[])confirmed.Values.Clone();
            var cdi = (decimal?[])confirmed.Cdi.Clone();
            var rates = months.GroupBy(m => m.Month).ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single().ReturnPct : (decimal?)null);
            foreach (var group in series.Points.GroupBy(p => p.Input.Month))
            {
                if (!index.TryGetValue(group.Key, out var i) || values[i] != null || group.Count() != 1) continue;
                var point = group.Single();
                values[i] = point.Gap == null && point.Input.Gap == null ? point.ReturnPct : rates.GetValueOrDefault(group.Key);
                cdi[i] = Published(point.Input);
            }
            RiskMetric Complete(RiskMetric verified, decimal?[] right, Kind kind)
            {
                var all = Measure(values, right, kind);
                return verified.N >= Minimum || verified.N >= all.N ? verified
                    : all with { Estimate = "estimated_months", EstimatedN = all.N - verified.N };
            }
            return row with
            {
                Volatility = Complete(row.Volatility, values, Kind.Volatility),
                Sharpe = Complete(row.Sharpe, cdi, Kind.Sharpe),
                Beta = Complete(row.Beta, benchmark, Kind.Beta)
            };
        }
        RiskRow Row(Sample s) => new(s.Scope, s.Key, Measure(s.Values, s.Values, Kind.Volatility),
            Measure(s.Values, s.Cdi, Kind.Sharpe), Measure(s.Values, benchmark, Kind.Beta));
        var rows = new List<RiskRow>();
        var pairs = new List<RiskPair>();
        void Append(IEnumerable<ReturnSeries> series, HashSet<string>? paired = null)
        {
            var sources = series.ToArray();
            var samples = sources.Select(Read).ToArray();
            for (int i = 0; i < samples.Length; i++)
            {
                var left = samples[i];
                rows.Add(sources[i].Scope == "instrument" ? InstrumentRow(sources[i], left) : Row(left));
                if (paired?.Contains(left.Key) == false) continue;
                for (int j = i; j < samples.Length; j++)
                {
                    if (paired?.Contains(samples[j].Key) == false) continue;
                    pairs.Add(new(left.Scope, left.Key, samples[j].Key, Measure(left.Values, samples[j].Values, Kind.Correlation)));
                }
            }
        }
        Append(report.Classes);
        // Every open position has a row. The largest ones enter the matrix, and closed positions only take the room left.
        var open = report.Instruments.Where(s => IsOpen(s, report.Through)).OrderByDescending(Weight)
            .ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
        var closed = report.Instruments.Except(open).OrderBy(s => s.Key, StringComparer.Ordinal)
            .Take(Math.Max(0, InstrumentLimit - open.Count));
        List<ReturnSeries> chosen = [.. open, .. closed];
        Append(chosen.OrderBy(s => s.Key, StringComparer.Ordinal), chosen.Take(InstrumentLimit).Select(s => s.Key).ToHashSet());
        var portfolio = Row(Read(report.Portfolio));
        // Keep verified metrics where possible. Never splice Dietz and TWR within a sample.
        if (report.DailyTwr is { Months.Count: > 0 } daily && portfolio.Volatility.N < Window)
        {
            var values = new decimal?[Window];
            var cdi = new decimal?[Window];
            var seen = new bool[Window];
            foreach (var m in daily.Months)
            {
                if (!index.TryGetValue(m.Month, out var i)) continue;
                if (seen[i]) { values[i] = null; continue; }
                seen[i] = true;
                if (!m.Provisional && m.Blockers.Count == 0) values[i] = m.ReturnPct;
            }
            // The CDI is independent of the quality of the Dietz valuation.
            foreach (var group in report.Portfolio.Points.GroupBy(p => p.Input.Month))
                if (index.TryGetValue(group.Key, out var i) && group.Count() == 1)
                    cdi[i] = Published(group.Single().Input);
            var twr = Row(new("portfolio", "BRL", values, cdi));
            static RiskMetric Choose(RiskMetric verified, RiskMetric estimate) =>
                verified.N >= Minimum || verified.N >= estimate.N ? verified : estimate with { Estimate = "daily_twr_with_rdb" };
            portfolio = portfolio with
            {
                Volatility = Choose(portfolio.Volatility, twr.Volatility),
                Sharpe = Choose(portfolio.Sharpe, twr.Sharpe),
                Beta = Choose(portfolio.Beta, twr.Beta)
            };
        }
        return new(report.Revision, months[0], months[^1], Minimum, "modified_dietz_monthly/verified/BRL + CDI",
            ibov?.Source, portfolio, rows, pairs, rates, Math.Max(0, open.Count - InstrumentLimit));
    }

    /// A repeated rate is not evidence: the month waits for the published one.
    private static decimal? Published(ReturnInput input) => input.CdiState == null ? input.CdiPct : null;

    private static decimal? Weight(ReturnSeries series) => series.Points[^1].Input.Balance ?? series.Points[^1].Input.Capital;

    /// The series of a closed position ends before the date of the report, or ends in zero.
    private static bool IsOpen(ReturnSeries series, string through) => series.Points.Count > 0 &&
        series.Points[^1].Input.Month == through[..7] && Weight(series) is null or > 0;

    private enum Kind { Volatility, Sharpe, Beta, Correlation }
    private static RiskMetric Measure(decimal?[] left, decimal?[] right, Kind kind)
    {
        int n = 0;
        double mx = 0, my = 0, xx = 0, yy = 0, xy = 0;
        for (int i = 0; i < Window; i++)
        {
            if (left[i] is not decimal a || right[i] is not decimal b) continue;
            double x = kind == Kind.Sharpe ? (double)(a - b) : (double)a, y = (double)b;
            n++;
            var dx = x - mx;
            mx += dx / n;
            var dy = y - my;
            my += dy / n;
            xx += dx * (x - mx);
            yy += dy * (y - my);
            xy += dx * (y - my);
        }
        if (n < Minimum) return new(null, n, "insufficient_overlap");
        if (kind == Kind.Volatility) return new(Math.Sqrt(xx * 12 / (n - 1)), n);
        if (kind == Kind.Sharpe) return xx <= 0 ? new(null, n, "constant_excess") : new(mx * Math.Sqrt(12 * (n - 1) / xx), n);
        if (yy <= 0) return new(null, n, kind == Kind.Beta ? "constant_benchmark" : "constant_series");
        if (kind == Kind.Beta) return new(xy / yy, n);
        return xx <= 0 ? new(null, n, "constant_series") : new(Math.Clamp(xy / Math.Sqrt(xx * yy), -1, 1), n);
    }
}
