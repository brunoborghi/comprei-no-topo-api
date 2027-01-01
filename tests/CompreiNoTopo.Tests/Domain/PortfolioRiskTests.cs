using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;
namespace CompreiNoTopo.Tests.Domain;

public class PortfolioRiskTests
{
    static ReturnSeries Series(string key, int offset = 0, int count = 12)
    {
        var points = new List<ReturnPoint>();
        for (int i = 0; i < count; i++)
        {
            var month = new DateOnly(2024, 1, 1).AddMonths(i + offset).ToString("yyyy-MM");
            var value = key == "D" ? 1 : key == "B" ? 3 - 2 * (i % 2) : 1 + 2 * (i % 2);
            points.Add(new(new(month, 100, 100, 0, 0, 0, 1, null, "fixture"), null, null, value, null, null, null, null));
        }
        return new("instrument", key, points, []);
    }
    static ReturnReport Report(params ReturnSeries[] series) => new("returns.v1", "r7", "2025-12-31", "modified_dietz_monthly",
        series[0] with { Scope = "portfolio", Key = "BRL" }, [], series.ToList(), 1);

    [Fact]
    public void TwrUsesClosedMonthsAndIndependentBenchmarkOverlap()
    {
        var a = Series("A", count: 14);
        var daily = new DailyTwr("fixture", a.Points.Select((p, i) =>
            new DailyTwrMonth(p.Input.Month, p.ReturnPct, null, null, i == 13, [], [])).ToList());
        var report = Report(a) with { DailyTwr = daily };
        var ibov = new MonthlyIbov("fixture", a.Points.Skip(1).ToDictionary(p => p.Input.Month, p => p.ReturnPct!.Value / 2));
        Assert.Null(PortfolioRisk.Build(report, [], ibov)!.Portfolio.Volatility.Estimate);
        var points = report.Portfolio.Points.Select((p, i) => p with
        {
            Input = p.Input with { Estimate = "curve", CdiPct = i == 0 ? null : 1 }
        }).ToList();
        report = report with { Portfolio = report.Portfolio with { Points = points } };
        var row = PortfolioRisk.Build(report, [], ibov)!.Portfolio;
        Assert.Equal(13, row.Volatility.N);
        Assert.Equal("daily_twr_with_rdb", row.Volatility.Estimate);
        Assert.Equal(12, row.Sharpe.N);
        Assert.Equal(Math.Sqrt(11), row.Sharpe.Value!.Value, 8);
        Assert.Equal(2, row.Beta.Value!.Value, 8);
        daily.Months[1] = daily.Months[1] with { ReturnPct = null };
        row = PortfolioRisk.Build(report, [], ibov)!.Portfolio;
        Assert.NotNull(row.Volatility.Value);
        Assert.Null(row.Sharpe.Value);
        Assert.Null(row.Beta.Value);
        Assert.Equal(11, row.Beta.N);
    }

    [Fact]
    public void IndependentOracle()
    {
        var a = Series("A");
        var index = a.Points.Select((p, i) => (p.Input.Month, v: (decimal)(i % 2))).ToDictionary(x => x.Month, x => x.v);
        var report = Report(a, Series("B"), Series("C", 1), Series("D"));
        var r = PortfolioRisk.Build(report, [], new("fixture", index))!;
        Assert.Equal(12 / Math.Sqrt(11), r.Portfolio.Volatility.Value!.Value, 9);
        Assert.Equal(Math.Sqrt(11), r.Portfolio.Sharpe.Value!.Value, 9);
        Assert.Equal(2d, r.Portfolio.Beta.Value!.Value, 9);
        Assert.Equal(-1d, r.Pairs.Single(p => p.Left == "A" && p.Right == "B").Correlation.Value!.Value, 9);
        Assert.Equal(new RiskMetric(null, 11, "insufficient_overlap"), r.Pairs.Single(p => p.Left == "A" && p.Right == "C").Correlation);
        Assert.Equal(0d, r.Rows.Single(s => s.Key == "D").Volatility.Value);
        Assert.Equal("constant_excess", r.Rows.Single(s => s.Key == "D").Sharpe.Reason);
        Assert.Equal("constant_series", r.Pairs.Single(p => p.Left == "A" && p.Right == "D").Correlation.Reason);
        // Flip two balanced pairs out of six: 8 aligned and 4 opposed.
        var partial = Series("P");
        for (int i = 0; i < 4; i++) partial.Points[i] = partial.Points[i] with { ReturnPct = 4 - partial.Points[i].ReturnPct };
        var pair = PortfolioRisk.Build(Report(a, partial), [])!.Pairs.Single(p => p.Left == "A" && p.Right == "P");
        Assert.Equal(1d / 3, pair.Correlation.Value!.Value, 9);
        var flat = PortfolioRisk.Build(report, [], new("fixture", index.ToDictionary(p => p.Key, p => 1m)))!;
        Assert.Equal(new RiskMetric(null, 12, "constant_benchmark"), flat.Portfolio.Beta);
        Assert.Equal(0, PortfolioRisk.Build(report, [])!.Portfolio.Beta.N);
    }

    [Fact]
    public void NoImputationOrMutation()
    {
        var a = Series("A");
        var b = Series("B");
        b.Points[0] = b.Points[0] with { Input = b.Points[0].Input with { Estimate = "fx" } };
        var r = Report(a, b, Series("Z", 0, 0));
        List<RateExposure> rates = [new("T1", "IPCA", "2029", 600, 3, "3Y", "fixture"), new("T2", "CDI", null, 400)];
        var before = System.Text.Json.JsonSerializer.Serialize(r);
        var result = PortfolioRisk.Build(r, rates)!;
        Assert.Equal(10, result.Pairs.Single(p => p.Left == "A" && p.Right == "B").Correlation.N);
        Assert.Equal(0, result.Rows.Single(x => x.Key == "Z").Volatility.N);
        Assert.Equal(-36d, result.Rates[0].Impact200Bp);
        Assert.Null(result.Rates[1].Impact200Bp);
        Assert.Equal(.6, rates.Where(x => x.Impact200Bp.HasValue).Sum(x => x.Balance) / rates.Sum(x => x.Balance));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(r));
        Assert.Null(PortfolioRisk.Build(r with { QualityVersion = 0 }, []));
        Assert.Equal(11, PortfolioRisk.Build(r with { Through = "2024-12-15" }, [])!.Portfolio.Volatility.N);
    }

    [Fact]
    public void DurationRequiresExactIdentityAndPricingDate()
    {
        var asset = new PortfolioAsset("x", "u", "T1", "Title", "Tesouro", "Gov", "BRL", 1, 500, 600, 1, 600, 500,
            YieldCurve: new("ipca", 5, "IPCA"), Pricing: new("observed", "2025-12-31", 600, 500, null, 1, "2029-01-01", []));
        var d = new DurationObservation("T1", "IPCA", "2029-01-01", "2025-12-31", 3, "3Y", "fixture");
        var inputs = new RiskInputs(null, [d]);
        Assert.Equal(-36d, inputs.Exposure(asset).Impact200Bp);
        Assert.Null(inputs.Exposure(asset with { Ticker = "T2" }).Impact200Bp);
        Assert.Null(inputs.Exposure(asset with { Pricing = asset.Pricing! with { AsOf = "2025-12-30" } }).Impact200Bp);
        Assert.Null(new RiskInputs(null, [d, d]).Exposure(asset).Impact200Bp);
    }

    [Fact]
    public void ProjectionIsReadOnlyAndReversible()
    {
        var summary = new PortfolioConsolidatedSummary(100, 100, 0, 0, null, [], "2025-12-31", Returns: Report(Series("A")));
        var snapshot = new PortfolioSnapshot("test", [], [], [], [], [], new() { ["FIIs"] = 100 }, "2025-12-31", summary, new(3, 3, 0, 0, 0, true, "current"));
        var exposed = PortfolioRisk.Attach(snapshot);
        Assert.Equal("r7", exposed.Risk!.Revision);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(exposed, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(12, json.GetProperty("risk").GetProperty("portfolio").GetProperty("volatility").GetProperty("n").GetInt32());
        Assert.Equal(snapshot, PortfolioRisk.Attach(exposed, enabled: false));
        Assert.Null(PortfolioRisk.Attach(snapshot with { Coverage = snapshot.Coverage! with { Status = "pending" } }).Risk);
        Assert.Null(snapshot.Risk);
    }

    /// A position of the given balance on the date of the report, with 12 verified months before it.
    static ReturnSeries Held(string key, decimal? balance, decimal? capital = 100)
    {
        var series = Series(key, 11, 13);
        series.Points[^1] = series.Points[^1] with { Input = series.Points[^1].Input with { Balance = balance, Capital = capital } };
        return series;
    }

    [Fact]
    public void EveryOpenPositionHasARowAndTheMatrixTakesTheLargest()
    {
        // Closed positions come first in the alphabet, and the largest position comes last.
        var series = Enumerable.Range(0, 22).Select(i => Series($"AAA{i:00}"))
            .Concat(Enumerable.Range(0, 24).Select(i => Held($"MMM{i:00}", 100 + i))).Append(Held("ZZZZ3", 9000)).ToArray();
        var result = PortfolioRisk.Build(Report(series), [])!;
        Assert.Equal(25, result.Rows.Count);
        Assert.DoesNotContain(result.Rows, r => r.Key.StartsWith("AAA", StringComparison.Ordinal));
        Assert.NotNull(result.Rows.Single(r => r.Key == "ZZZZ3").Volatility.Value);
        var paired = result.Pairs.SelectMany(p => new[] { p.Left, p.Right }).ToHashSet();
        Assert.Equal(Enumerable.Range(5, 19).Select(i => $"MMM{i:00}").Append("ZZZZ3").ToHashSet(), paired);
        Assert.Equal(210, result.Pairs.Count);
        Assert.Equal(5, result.OmittedInstruments);
        // The order of the output does not reveal the weights.
        Assert.Equal(result.Rows.Select(r => r.Key).Order(StringComparer.Ordinal), result.Rows.Select(r => r.Key));
        Assert.All(result.Pairs, p => Assert.True(string.CompareOrdinal(p.Left, p.Right) <= 0));
    }

    [Fact]
    public void ClosedPositionsOnlyFillTheRoomThatIsLeft()
    {
        var closed = Held("AAA00", 0, 0);
        var small = PortfolioRisk.Build(Report(closed, Series("AAA01"), Held("ZZZZ3", 1)), [])!;
        Assert.Equal(["AAA00", "AAA01", "ZZZZ3"], small.Rows.Select(r => r.Key));
        Assert.Equal(0, small.OmittedInstruments);
        var full = PortfolioRisk.Build(Report([closed, .. Enumerable.Range(0, 20).Select(i => Held($"ZZZ{i:00}", 1))]), [])!;
        Assert.DoesNotContain(full.Rows, r => r.Key == "AAA00");
        Assert.Equal(0, full.OmittedInstruments);
    }

    [Fact]
    public void WithoutABalanceTheWeightIsTheCostAndThePositionIsStillOpen()
    {
        var series = Enumerable.Range(0, 20).Select(i => Held($"MMM{i:00}", 100)).Append(Held("ZZZ1", null, 500)).Append(Held("ZZZ2", null, null)).ToArray();
        var result = PortfolioRisk.Build(Report(series), [])!;
        Assert.Equal(22, result.Rows.Count);
        Assert.Contains(result.Pairs, p => p.Right == "ZZZ1");
        Assert.DoesNotContain(result.Pairs, p => p.Right == "ZZZ2");
    }

    [Fact]
    public void MonthsWithoutConfirmedIncomeAreNotCountedAndTheReasonIsTheMissingMonths()
    {
        var held = Held("ZZZZ3", 9000);
        for (int i = 0; i < held.Points.Count; i++)
            held.Points[i] = held.Points[i] with { ReturnPct = null, Gap = "income_coverage", Input = held.Points[i].Input with { Gap = "income_coverage", Income = null } };
        var index = held.Points.ToDictionary(p => p.Input.Month, _ => 1m);
        var row = PortfolioRisk.Build(Report([Series("AAA"), held]), [], new("fixture", index))!.Rows.Single(r => r.Key == "ZZZZ3");
        var missing = new RiskMetric(null, 0, "insufficient_overlap");
        Assert.Equal((missing, missing, missing), (row.Volatility, row.Sharpe, row.Beta));
    }

    /// The first months of a position without confirmed income: the observed series is empty and the management view has the rate.
    static (ReturnSeries Observed, ManagementInstrument Management) Uncovered(string key, int months, int count = 14)
    {
        var series = Series(key, 24 - count, count);
        var rates = series.Points.Take(months).Select(p => new ManagementInstrumentMonth(p.Input.Month, p.ReturnPct!.Value, "estimated", "income_coverage", ["known_payments_only"])).ToList();
        for (int i = 0; i < months; i++)
            series.Points[i] = series.Points[i] with { ReturnPct = null, Gap = "income_coverage", Input = series.Points[i].Input with { Gap = "income_coverage", Income = null } };
        return (series, new(key, null, "estimated", null, count, [], null, null) { EstimatedMonths = rates });
    }

    static ReturnReport With(ReturnReport report, params ManagementInstrument[] instruments) =>
        report with { ManagementScope = new([]) { Instruments = [.. instruments] } };

    [Fact]
    public void EstimatedMonthsCompleteTheSampleOfTheInstrumentAndAreCounted()
    {
        var full = Series("ZZZZ3", 10, 14);
        var (observed, management) = Uncovered("ZZZZ3", 5);
        // The first month has no reference: it is out of the beta alone.
        var ibov = new MonthlyIbov("fixture", full.Points.Skip(1).ToDictionary(p => p.Input.Month, p => p.ReturnPct!.Value / 2));
        var expected = PortfolioRisk.Build(Report(Series("AAA"), full), [], ibov)!.Rows.Single(r => r.Key == "ZZZZ3");
        var result = PortfolioRisk.Build(With(Report(Series("AAA"), observed), management), [], ibov)!;
        var row = result.Rows.Single(r => r.Key == "ZZZZ3");
        Assert.Equal(expected.Volatility with { Estimate = "estimated_months", EstimatedN = 5 }, row.Volatility);
        Assert.Equal(expected.Sharpe with { Estimate = "estimated_months", EstimatedN = 5 }, row.Sharpe);
        Assert.Equal(expected.Beta with { Estimate = "estimated_months", EstimatedN = 4 }, row.Beta);
        Assert.Equal((14, 14, 13), (row.Volatility.N, row.Sharpe.N, row.Beta.N));

        // The correlation, the other rows and the portfolio keep the confirmed months alone.
        Assert.Equal(9, result.Pairs.Single(p => p.Left == "ZZZZ3").Correlation.N);
        Assert.Null(result.Pairs.Single(p => p.Left == "ZZZZ3").Correlation.Estimate);
        var before = PortfolioRisk.Build(Report(Series("AAA"), observed), [], ibov)!;
        Assert.Equal(before.Portfolio, result.Portfolio);
        Assert.Equal(before.Rows[0], result.Rows[0]);
        Assert.Equal(before.Pairs, result.Pairs);

        var json = System.Text.Json.JsonSerializer.SerializeToElement(row, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(5, json.GetProperty("volatility").GetProperty("estimatedN").GetInt32());
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(result.Rows[0], System.Text.Json.JsonSerializerOptions.Web)
            .GetProperty("volatility").TryGetProperty("estimatedN", out _));
    }

    [Theory]
    [InlineData(2, 14, 12, null)] // Twelve confirmed months are enough.
    [InlineData(3, 14, 14, 3)]
    [InlineData(5, 12, 12, 5)]
    [InlineData(5, 11, 11, 5)]
    public void ConfirmedMonthsComeFirstAndTheMinimumCountsBoth(int estimated, int count, int n, int? marked)
    {
        var (observed, management) = Uncovered("ZZZZ3", estimated, count);
        var metric = PortfolioRisk.Build(With(Report(observed), management), [])!.Rows.Single().Volatility;
        Assert.Equal((n, marked, marked == null ? null : "estimated_months"), (metric.N, metric.EstimatedN, metric.Estimate));
        Assert.Equal(n >= 12, metric.Value != null);
        Assert.Equal(n >= 12 ? null : "insufficient_overlap", metric.Reason);
    }

    [Fact]
    public void AMonthTheObservedSeriesAlreadyEstimatesCountsAsEstimated()
    {
        // An income proven by the official file: the observed series has the rate and calls it estimated.
        var (observed, management) = Uncovered("ZZZZ3", 5);
        observed.Points[8] = observed.Points[8] with { Input = observed.Points[8].Input with { Estimate = "distribution" } };
        var metric = PortfolioRisk.Build(With(Report(observed), management), [])!.Rows.Single().Volatility;
        // The month and the one that opens on it.
        Assert.Equal((14, 7), (metric.N, metric.EstimatedN));
        // Nothing published: what the observed series estimates still counts.
        var alone = PortfolioRisk.Build(With(Report(observed), management with { EstimatedMonths = [] }), [])!.Rows.Single().Volatility;
        Assert.Equal((9, 2, "estimated_months"), (alone.N, alone.EstimatedN, alone.Estimate));
    }

    [Theory]
    [InlineData("distribution", 36, 36)]
    [InlineData("equity_income", 36, 36)]
    [InlineData("curve", 0, null)] // A contract on its curve keeps the confirmed months alone.
    [InlineData("asset_curve", 0, null)]
    [InlineData("estimated_ipca", 0, null)]
    public void DozensOfMonthsTheObservedSeriesEstimatesAreASampleWithoutAnyIndex(string estimate, int n, int? marked)
    {
        // Every income of a fund is proven by the official file, so no month is published apart.
        var held = Series("ZZZZ11", -12, 36);
        for (int i = 0; i < held.Points.Count; i++)
            held.Points[i] = held.Points[i] with { Input = held.Points[i].Input with { Estimate = estimate, CdiPct = null } };
        var management = new ManagementInstrument("ZZZZ11", null, "estimated", null, 36, [], null, null);
        var row = PortfolioRisk.Build(With(Report(held), management), [])!.Rows.Single();
        Assert.Equal((n, marked, marked != null), (row.Volatility.N, row.Volatility.EstimatedN, row.Volatility.Value != null));
        // Without the CDI and the Ibovespa only what compares with them is missing.
        Assert.Equal((0, 0), (row.Sharpe.N, row.Beta.N));
        // A closed position stays out.
        Assert.Equal(0, PortfolioRisk.Build(With(Report(held)), [])!.Rows.Single().Volatility.N);
    }

    [Fact]
    public void AMonthAtCostOrOfAClosedPositionStaysOut()
    {
        var (observed, management) = Uncovered("ZZZZ3", 5);
        // The months at cost and their closed neighbours are not published as estimated.
        var metric = PortfolioRisk.Build(With(Report(observed), management with { EstimatedMonths = [.. management.EstimatedMonths.Skip(2)] }), [])!.Rows.Single().Volatility;
        Assert.Equal((12, 3), (metric.N, metric.EstimatedN));
        // A closed position is not in the management view.
        var closed = PortfolioRisk.Build(With(Report(observed)), [])!.Rows.Single().Volatility;
        Assert.Equal(new RiskMetric(null, 9, "insufficient_overlap"), closed);
    }

    [Fact]
    public void BoundedMatrix()
    {
        var r = Report(Enumerable.Range(0, 25).Select(i => Series($"T{i:00}", -12, 36)).ToArray());
        var result = PortfolioRisk.Build(r, [])!;
        Assert.Equal(210, result.Pairs.Count);
        Assert.Equal(25, result.Rows.Count);
        Assert.Equal(5, result.OmittedInstruments);
        Assert.Equal(36, result.Portfolio.Volatility.N);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result).Length;
        Assert.InRange(bytes, 1, 64000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) PortfolioRisk.Build(r, []);
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / 100;
        Console.WriteLine($"risk21 elapsed100={sw.Elapsed.TotalMilliseconds}ms allocated={allocated} bytes json={bytes}");
    }
}