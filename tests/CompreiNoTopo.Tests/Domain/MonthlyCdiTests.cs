using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

/// The CDI of each month beside the return: the tail the source did not publish yet, and the month of the first purchase.
public sealed class MonthlyCdiTests
{
    const double Rate = 0.05;

    static PortfolioTransaction Buy(string date, string ticker = "FAKE3", string cls = "Ações BR") =>
        new(ticker + date, "u", date, "Negociação", "Compra", ticker, cls, 10, 10, 100, 0, "Confirmado", "");

    static Dictionary<DateOnly, double> Rates(DateOnly from, DateOnly last) => Enumerable.Range(0, last.DayNumber - from.DayNumber + 1)
        .Select(from.AddDays).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => Rate);

    static ReturnReport Build(DateOnly end, Dictionary<DateOnly, double> cdi, params PortfolioTransaction[] rows)
    {
        var months = new Dictionary<string, double>();
        for (var m = new DateOnly(2025, 1, 1); m <= end; m = m.AddMonths(1)) months[m.ToString("yyyy-MM")] = m.Month % 2 == 0 ? 10 : 11;
        string[] tickers = [.. rows.Select(r => r.Ticker!).Distinct()];
        return PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], end, new(AsOfDate: end,
            HistoricalDailyCdiPct: cdi, RawCloseBasis: true,
            CorporateDividendsByTicker: tickers.ToDictionary(t => t, _ => new List<HistoricalDividendEvent>()),
            MonthlyClosesByTicker: tickers.ToDictionary(t => t, _ => (IReadOnlyDictionary<string, double>)months))).Returns!;
    }

    static decimal Compound(int days) => ((decimal)Math.Pow(1 + Rate / 100, days) - 1) * 100;
    static int BusinessDays(DateOnly from, DateOnly through) => Rates(from, through).Count;
    static ReturnInput Input(ReturnReport report, string month) => Assert.Single(report.Instruments).Points.Single(p => p.Input.Month == month).Input;

    static readonly DateOnly Start = new(2026, 10, 1);

    [Fact]
    public void TheLastRateStandsForTheDaysAfterItAndMarksTheMonth()
    {
        // The rate of 31/12 was not published by 02/01, and no business day of January has passed.
        var report = Build(new(2027, 1, 2), Rates(Start, new(2026, 12, 30)), Buy("2026-10-01"));
        var december = Input(report, "2026-12");
        Assert.Equal(Compound(BusinessDays(new(2026, 12, 1), new(2026, 12, 31))), december.CdiPct!.Value, 10);
        Assert.Equal("carried_cdi", december.CdiState);
        Assert.Null(Input(report, "2026-11").CdiState);

        // January has no value and says why. It takes nothing from the months before it.
        var january = Input(report, "2027-01");
        Assert.Null(january.CdiPct);
        Assert.Equal("no_business_day", january.CdiState);
        var window = Assert.Single(report.Portfolio.Windows);
        Assert.Equal(("2026-10", "2026-12"), (window.From, window.Through));
        Assert.NotNull(report.Portfolio.Points.Single(p => p.Input.Month == "2026-12").CommonCdiPct);
        Assert.Equal("carried_cdi", report.Portfolio.Points.Single(p => p.Input.Month == "2026-12").Input.CdiState);
        Assert.Equal("carried_cdi", report.ManagementScope!.Months.Single(m => m.Month == "2026-12").CdiState);
        // Only the index is estimated. The return of the asset keeps its own quality.
        Assert.Equal("verified", report.Portfolio.Points.Single(p => p.Input.Month == "2026-12").Quality);
    }

    [Fact]
    public void AMonthWithoutAnyRateOfItsOwnIsEstimatedFromTheLastOne()
    {
        var january = Input(Build(new(2027, 1, 5), Rates(Start, new(2026, 12, 30)), Buy("2026-10-01")), "2027-01");
        Assert.Equal(Compound(2), january.CdiPct!.Value, 10);
        Assert.Equal("carried_cdi", january.CdiState);
    }

    [Fact]
    public void TheLastRateIsRepeatedForSevenDaysAtMost()
    {
        var cdi = Rates(Start, new(2026, 12, 18));
        Assert.Equal("carried_cdi", Input(Build(new(2026, 12, 25), cdi, Buy("2026-10-01")), "2026-12").CdiState);
        var late = Input(Build(new(2026, 12, 28), cdi, Buy("2026-10-01")), "2026-12");
        Assert.Null(late.CdiPct);
        Assert.Null(late.CdiState);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(30)] // The last business day of the month, with the next month published.
    public void AHoleInTheSeriesIsNotFilled(int day)
    {
        var cdi = Rates(Start, new(2026, 12, 31));
        cdi.Remove(new(2026, 11, day == 15 ? 16 : 30));
        var report = Build(new(2026, 12, 31), cdi, Buy("2026-10-01"));
        Assert.Null(Input(report, "2026-11").CdiPct);
        Assert.Null(Input(report, "2026-11").CdiState);
        Assert.NotNull(Input(report, "2026-12").CdiPct);
        Assert.Null(Input(report, "2026-12").CdiState);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-100)]
    public void AnInvalidRateIsNotTheLastOne(double invalid)
    {
        var cdi = Rates(Start, new(2026, 12, 30));
        cdi[new(2026, 12, 31)] = invalid;
        var december = Input(Build(new(2026, 12, 31), cdi, Buy("2026-10-01")), "2026-12");
        Assert.Equal(Compound(BusinessDays(new(2026, 12, 1), new(2026, 12, 31))), december.CdiPct!.Value, 10);
        Assert.Equal("carried_cdi", december.CdiState);
        Assert.Null(Input(Build(new(2026, 12, 31), [], Buy("2026-10-01")), "2026-12").CdiPct);
    }

    [Theory]
    [InlineData("2026-10-14")]
    [InlineData("2026-10-17")] // A Saturday.
    [InlineData("2026-10-30")]
    public void TheFirstMonthCountsFromTheDayOfThePurchase(string date)
    {
        var day = DateOnly.Parse(date);
        var end = new DateOnly(2026, 12, 31);
        var report = Build(end, Rates(Start, end), Buy(date));
        foreach (var series in new[] { report.Instruments.Single(), report.Classes.Single(), report.Portfolio })
        {
            var first = series.Points[0];
            Assert.Equal(Compound(BusinessDays(day, new(2026, 10, 31))), first.Input.CdiPct!.Value, 10);
            Assert.Null(first.Input.CdiState);
            Assert.Equal(first.Input.CdiPct, first.CommonCdiPct);
            Assert.Equal("2026-10", series.Windows.Single().From);
            // Since the first purchase the two sides have the same months, and the CDI the same days.
            Assert.Equal(Compound(BusinessDays(day, end)), series.Points[^1].CommonCdiPct!.Value, 9);
            Assert.Equal(series.Points[^1].LinkedPct, series.Points[^1].CommonPortfolioPct);
        }
    }

    [Fact]
    public void APurchaseAfterTheLastBusinessDayOfTheMonthLeavesTheNextOnesAlone()
    {
        var end = new DateOnly(2026, 12, 31);
        var points = Build(end, Rates(Start, end), Buy("2026-10-31")).Instruments.Single().Points;
        Assert.Equal((null, "no_business_day"), (points[0].Input.CdiPct, points[0].Input.CdiState));
        Assert.Equal(Compound(BusinessDays(new(2026, 11, 1), end)), points[^1].CommonCdiPct!.Value, 9);
    }

    [Fact]
    public void OnlyTheMonthOfAPartialOpeningChanges()
    {
        var end = new DateOnly(2026, 12, 31);
        var cdi = Rates(Start, end);
        var whole = Build(end, cdi, Buy("2026-10-01"));
        var october = Compound(BusinessDays(Start, new(2026, 10, 31)));
        Assert.Equal(october, Input(whole, "2026-10").CdiPct!.Value, 10);
        // The portfolio opened on the first day. Another asset bought later in the month does not shorten it.
        var both = Build(end, cdi, Buy("2026-10-01"), Buy("2026-10-20", "FAKE4"), Buy("2026-11-20", "FAKE11", "FIIs"));
        Assert.Equal(whole.Portfolio.Points.Select(p => p.Input.CdiPct), both.Portfolio.Points.Select(p => p.Input.CdiPct));
        Assert.Equal(whole.Portfolio.Points.Select(p => p.Input.CdiPct), both.Classes.Single(c => c.Key == "Ações BR").Points.Select(p => p.Input.CdiPct));
        // With no asset from the first day, the earliest purchase opens the portfolio.
        var later = Build(end, cdi, Buy("2026-10-14"), Buy("2026-10-20", "FAKE4"));
        Assert.Equal(Compound(BusinessDays(new(2026, 10, 14), new(2026, 10, 31))), later.Portfolio.Points[0].Input.CdiPct!.Value, 10);
        // Every month after the first is the one of before.
        Assert.Equal(whole.Portfolio.Points.Skip(1).Select(p => p.Input.CdiPct), later.Portfolio.Points.Skip(1).Select(p => p.Input.CdiPct));
    }

    [Fact]
    public void TheSharpeGainsTheOpeningMonthAndNeverAnEstimatedRate()
    {
        var end = new DateOnly(2026, 12, 31);
        var cdi = Rates(new(2025, 1, 1), end);
        RiskRow Row(string from, Dictionary<DateOnly, double> rates) => PortfolioRisk.Build(Build(end, rates, Buy(from)), [])!.Rows.Single(r => r.Scope == "instrument");

        // Complete since the first day: the figure is the one of the months alone.
        var whole = Row("2025-12-01", cdi);
        Assert.Equal(13, whole.Sharpe.N);
        // The month of the purchase has a return and now a CDI: both figures use the same months.
        var partial = Row("2025-12-15", cdi);
        Assert.Equal((13, 13), (partial.Volatility.N, partial.Sharpe.N));
        Assert.NotNull(partial.Sharpe.Value);

        // A repeated rate waits for the published one.
        cdi.Remove(end);
        var waiting = Row("2025-12-01", cdi);
        Assert.Equal((13, 12), (waiting.Volatility.N, waiting.Sharpe.N));
        Assert.Equal(whole.Volatility, waiting.Volatility);
    }

    [Fact]
    public void TheMarkIsStoredAndAbsentWhenTheRateIsPublished()
    {
        var report = Build(new(2027, 1, 2), Rates(Start, new(2026, 12, 30)), Buy("2026-10-01"));
        var restored = FirestorePortfolioRepository.UnpackReturns(FirestorePortfolioRepository.PackReturns(report))!;
        Assert.Equal(report.Portfolio.Points, restored.Portfolio.Points);
        var points = JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web).GetProperty("portfolio").GetProperty("points");
        Assert.False(points[1].GetProperty("input").TryGetProperty("cdiState", out _));
        Assert.Equal("carried_cdi", points[2].GetProperty("input").GetProperty("cdiState").GetString());
    }
}
