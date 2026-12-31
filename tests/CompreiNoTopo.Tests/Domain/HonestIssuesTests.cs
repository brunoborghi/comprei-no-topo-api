using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

/// Wave 2 of pendencias-da-carteira: the report names only what really is an approximation.
public class HonestIssuesTests
{
    const string Owner = "owner";
    static readonly DividendsConsolidatedSummary NoIncome = new(0, 0, 0, 0, 0, [], [], []);

    static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    static IEnumerable<DateOnly> Range(string from, string to) =>
        Enumerable.Range(0, D(to).DayNumber - D(from).DayNumber + 1).Select(D(from).AddDays);
    static IEnumerable<DateOnly> Business(string from, string to) => Range(from, to).Where(FixedIncomeYieldEngine.IsBusinessDay);

    static PortfolioTransaction Row(string ticker, string day, double quantity = 10, double amount = 100, string type = "Compra",
        string assetClass = "Ações BR", string currency = "BRL") =>
        new($"{ticker}-{day}-{type}", Owner, day, "Negociação", type, ticker, assetClass, quantity, amount / quantity,
            amount, 0, "Confirmado", "", Currency: currency, ExternalId: $"inv10:{ticker}-{day}-{type}");

    static Dictionary<(string, DateOnly), decimal> Prices(string ticker, IEnumerable<DateOnly> days) =>
        days.ToDictionary(d => (ticker, d), _ => 10m);
    static Dictionary<string, List<HistoricalDividendEvent>> Events(string ticker, params HistoricalDividendEvent[] events) =>
        new(StringComparer.OrdinalIgnoreCase) { [ticker] = [.. events] };

    static DailyTwr Daily(string end, ConsolidationMarketContext market, params PortfolioTransaction[] rows) =>
        DailyTwr.Build(rows, D(end), market, NoIncome)!;

    // ---- D2.1

    [Fact]
    public void AMonthPricedOnEverySessionHasNoCarriedPrice()
    {
        // January 2024 has four weekends and a holiday on the first.
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("AAAA3", Business("2024-01-02", "2024-02-05")));
        var month = Daily("2024-02-05", market, Row("AAAA3", "2024-01-02")).Months[0];
        Assert.DoesNotContain("carried_price", month.Estimates.Keys);
        Assert.DoesNotContain("price_older_than_week", month.Estimates.Keys);
    }

    [Theory]
    // From Friday the 9th to Friday the 16th of February 2024, with no price after the first day.
    // Carnival closes the exchange in reais on the 12th and the 13th.
    [InlineData("Ações BR", "BRL", 2)]
    [InlineData("Stocks EUA", "USD", 4)]
    [InlineData("Cripto", "BRL", 6)]
    public void OnlyTheSessionsOfTheMarketOfTheAssetCountAndNeverTheCurrentDay(string assetClass, string currency, int expected)
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("SYNX", [D("2024-02-09")]),
            DailyPtaxSales: Range("2024-02-01", "2024-02-16").ToDictionary(d => d, _ => 5d));
        var month = Daily("2024-02-16", market, Row("SYNX", "2024-02-09", assetClass: assetClass, currency: currency)).Months.Single();
        Assert.Equal(expected, month.Estimates["carried_price"]);
    }

    [Fact]
    public void LedgerCostCountsSessionsOnly()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("OTHER3", [D("2024-01-05")]));
        // Friday the 5th to Tuesday the 9th: Friday and Monday. Tuesday is the current day.
        Assert.Equal(2, Daily("2024-01-09", market, Row("AAAA3", "2024-01-05")).Months.Single().Estimates["ledger_cost"]);
        Assert.DoesNotContain("ledger_cost", Daily("2024-01-05", market, Row("AAAA3", "2024-01-05")).Months.Single().Estimates.Keys);
    }

    [Fact]
    public void AWeekOfAgeIsFiveSessions()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("AAAA3", [D("2024-01-05")]));
        int Old(string end) => Daily(end, market, Row("AAAA3", "2024-01-05")).Months.Single().Estimates.GetValueOrDefault("price_older_than_week");
        // The fifth session without a price is the 12th. The sixth, Monday the 15th, is the first one too old.
        Assert.Equal(0, Old("2024-01-15"));
        Assert.Equal(1, Old("2024-01-16"));
        Assert.Equal(2, Old("2024-01-17"));
    }

    [Theory]
    [InlineData("RDB-X")]
    [InlineData("LCA-X")]
    public void TheCdiOfTheCurrentDayIsNotMissingYet(string ticker)
    {
        var row = Row(ticker, "2024-01-02", assetClass: "Renda Fixa") with { YieldCurve = new("pct_cdi", 100), Quantity = null, UnitPrice = null };
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("OTHER3", [D("2024-01-02")]),
            HistoricalDailyCdiPct: Business("2024-01-02", "2024-01-09").ToDictionary(d => d, _ => 0.05));
        var today = Daily("2024-01-10", market, row).Months.Single();
        Assert.Empty(today.MissingCdiDates);
        Assert.DoesNotContain("missing_cdi", today.Estimates.Keys);
        Assert.DoesNotContain("carried_cdi", today.Estimates.Keys);

        var later = Daily("2024-01-11", market, row).Months.Single();
        Assert.Equal([D("2024-01-10")], later.MissingCdiDates);
        Assert.Equal((1, 1), (later.Estimates["missing_cdi"], later.Estimates["carried_cdi"]));
        // The day still accrues on the last rate, as before.
        Assert.True(today.ClosingBalanceBrl > Daily("2024-01-09", market, row).Months.Single().ClosingBalanceBrl);
    }

    // ---- D2.2

    static ConsolidatedDividendEntry Paid(string id, string date, double net, string ticker = "AAAA3", string currency = "BRL") =>
        new(id, date, date, ticker, "Ações BR", "Dividendo", 1, net, currency, 1, net, "test", "payment");

    static Dictionary<string, PaymentComparison> Compare(ConsolidatedDividendEntry[] file, ConsolidatedDividendEntry[] book,
        string from = "2024-01-01", string through = "2024-12-31", string end = "2024-12-31") =>
        DailyTwr.Build([Row("AAAA3", "2024-01-02")], D(end), new(DailyBrlPrices: Prices("AAAA3", [D("2024-01-02")]),
                InvestorPayments: new(Owner, D(from), D(through), file)), NoIncome with { Entries = [.. book] })!
            .Months.Where(m => m.PaymentComparison != null).ToDictionary(m => m.Month, m => m.PaymentComparison!);

    static PaymentComparison One(ConsolidatedDividendEntry[] file, ConsolidatedDividendEntry[] book) => Assert.Single(Compare(file, book)).Value;

    [Theory]
    [InlineData("2024-03-11", 100, 1, 0, 0, 0)]
    [InlineData("2024-03-15", 100, 1, 0, 0, 0)]
    [InlineData("2024-03-16", 100, 0, 1, 1, 0)]
    [InlineData("2024-03-10", 102, 1, 0, 0, 0)]
    [InlineData("2024-03-10", 110, 0, 0, 0, 1)]
    [InlineData("2024-03-12", 110, 0, 0, 0, 1)]
    public void APaymentMatchesWithinFiveDaysAndTwoPercent(string day, double net, int matched, int fileOnly, int bookOnly, int different) =>
        Assert.Equal(new PaymentComparison(matched, fileOnly, bookOnly, different), One([Paid("f", day, net)], [Paid("b", "2024-03-10", 100)]));

    [Fact]
    public void SmallPaymentsMayDifferByFiveCentsAndDollarsByFivePercent()
    {
        Assert.Equal(new PaymentComparison(1, 0, 0, 0), One([Paid("f", "2024-03-10", 0.55)], [Paid("b", "2024-03-10", 0.5)]));
        Assert.Equal(new PaymentComparison(0, 0, 0, 1), One([Paid("f", "2024-03-10", 0.57)], [Paid("b", "2024-03-10", 0.5)]));
        // The file is in reais. Only the book knows that the money was in dollars.
        Assert.Equal(new PaymentComparison(1, 0, 0, 0), One([Paid("f", "2024-03-10", 104)], [Paid("b", "2024-03-10", 100, currency: "USD")]));
        Assert.Equal(new PaymentComparison(0, 0, 0, 1), One([Paid("f", "2024-03-10", 104)], [Paid("b", "2024-03-10", 100)]));
    }

    [Fact]
    public void TheNearestPaymentIsTakenAndEachOneServesOnce()
    {
        Assert.Equal(new PaymentComparison(1, 0, 1, 0), One([Paid("f", "2024-03-10", 100)],
            [Paid("b1", "2024-03-07", 100), Paid("b2", "2024-03-11", 100)]));
        // Two payments of different values, both credited a day later: the value tells which is which.
        Assert.Equal(new PaymentComparison(2, 0, 0, 0), One([Paid("f1", "2024-03-11", 100), Paid("f2", "2024-03-12", 40)],
            [Paid("b1", "2024-03-10", 100), Paid("b2", "2024-03-11", 40)]));
        // The same money in one credit or in two.
        Assert.Equal(new PaymentComparison(1, 0, 0, 0), One([Paid("f1", "2024-03-10", 60), Paid("f2", "2024-03-10", 40)],
            [Paid("b", "2024-03-10", 100)]));
        Assert.Equal(new PaymentComparison(0, 1, 1, 0), One([Paid("f", "2024-03-10", 100)], [Paid("b", "2024-03-10", 100, "BBBB3")]));
    }

    [Fact]
    public void APairAcrossTwoMonthsIsCountedOnceInTheMonthOfTheFile()
    {
        var months = Compare([Paid("f", "2024-04-01", 100)], [Paid("b", "2024-03-29", 100)]);
        Assert.Equal(new PaymentComparison(1, 0, 0, 0), Assert.Single(months).Value);
        Assert.Equal("2024-04", months.Keys.Single());
        // The same just outside the window of the file: it may match, and alone it is not an issue.
        Assert.Equal(new PaymentComparison(1, 0, 0, 0), Assert.Single(Compare([Paid("f", "2024-04-01", 100)],
            [Paid("b", "2024-03-29", 100), Paid("c", "2024-03-28", 7)], from: "2024-04-01")).Value);
    }

    // ---- D2.3

    static readonly HistoricalDividendEvent Rest = new(D("2024-02-14"), 0.5, "BRL", Source: "yahoo", EventId: "feed", RecordDate: D("2024-02-14"));

    static ReturnReport Report(string end, ConsolidationMarketContext market, params PortfolioTransaction[] rows) =>
        PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], D(end), market).Returns!;

    [Fact]
    public void AMonthWithoutAnApproximationIsVerified()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("AAAA3", Business("2024-01-02", "2024-03-28")),
            CorporateDividendsByTicker: Events("AAAA3", Rest));
        var months = Report("2024-03-29", market, Row("AAAA3", "2024-01-02")).DailyTwr!.Months;
        // Only February has a right that nobody dated.
        Assert.Equal(["verified", "estimated", "verified"], months.Select(m => m.Quality));
        Assert.Equal(["known_payments_only"], months[1].Estimates.Keys);
        Assert.Empty(months[0].Estimates);
    }

    [Fact]
    public void AFailedCollectionMarksOnlyTheMonthsThatHeldTheTicker()
    {
        PortfolioTransaction[] rows = [Row("AAAA3", "2024-01-02"), Row("BBBB3", "2024-02-01"), Row("BBBB3", "2024-02-20", type: "Venda")];
        var prices = Prices("AAAA3", Business("2024-01-02", "2024-03-28"));
        foreach (var (key, value) in Prices("BBBB3", Business("2024-02-01", "2024-02-20"))) prices[key] = value;
        var both = new Dictionary<string, List<HistoricalDividendEvent>> { ["AAAA3"] = [], ["BBBB3"] = [] };
        var market = new ConsolidationMarketContext(DailyBrlPrices: prices, CorporateDividendsByTicker: both);
        string[] Quality(ConsolidationMarketContext context) => [.. Report("2024-03-29", context, rows).DailyTwr!.Months.Select(m => m.Quality)];

        Assert.Equal(["verified", "verified", "verified"], Quality(market));
        string[] february = ["verified", "estimated", "verified"];
        Assert.Equal(february, Quality(market with { IncomeUnavailable = new HashSet<string> { "BBBB3" } }));
        Assert.Equal(february, Quality(market with { SplitFeedFailed = new HashSet<string> { "BBBB3" } }));
        Assert.Equal(february, Quality(market with { CorporateDividendsByTicker = Events("AAAA3") }));
        // The feed answered and has nothing for it: that is an answer.
        Assert.Equal(["verified", "verified", "verified"], Quality(market with
        {
            CorporateDividendsByTicker = Events("AAAA3"),
            SplitCoverageFrom = new Dictionary<string, DateOnly> { ["BBBB3"] = D("2015-01-01") }
        }));
    }

    [Fact]
    public void AnRdbCountsOnceAMonthAndTheStatementIsEvidence()
    {
        PortfolioTransaction Rdb(string ticker) => Row(ticker, "2024-01-02", assetClass: "Renda Fixa") with { YieldCurve = new("pct_cdi", 100) };
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("OTHER3", [D("2024-01-02")]),
            HistoricalDailyCdiPct: Business("2024-01-02", "2024-02-29").ToDictionary(d => d, _ => 0.05),
            BankMarks: [new BankMark(Owner, "RDB-X", D("2024-01-31"), 101, 101, new string('0', 64))]);
        var months = Daily("2024-02-29", market, Rdb("RDB-X"), Rdb("RDB-Y")).Months;
        // The statement closes January for the one it names. February has no closing statement for either.
        Assert.Equal([1, 2], months.Select(m => m.Estimates["rdb_gross_cdi"]));
        Assert.All(months, m => Assert.DoesNotContain("bank_statement", m.Estimates.Keys));
        Assert.Equal(1, months[0].Evidence["bank_statement"]);
        Assert.Empty(months[1].Evidence);
    }

    [Theory]
    [InlineData("RDB-X", "rdb_gross_cdi")]
    [InlineData("LF-X", "contract_curve")]
    public void AContractBetweenTwoClosingStatementsIsNotAnEstimate(string ticker, string code)
    {
        // March 2024 ends on a Sunday, after Good Friday: its last business day is Thursday the 28th.
        BankMark Mark(string day) => new(Owner, ticker, D(day), 101, 101, new string('0', 64));
        string[] Estimated(string end, PortfolioTransaction[] rows, params BankMark[] marks) => [.. Daily(end,
            new ConsolidationMarketContext(DailyBrlPrices: Prices("OTHER3", [D("2024-01-02")]),
                HistoricalDailyCdiPct: Business("2024-01-02", "2024-04-30").ToDictionary(d => d, _ => 0.05), BankMarks: marks), rows)
            .Months.Where(m => m.Estimates.ContainsKey(code)).Select(m => m.Month)];
        PortfolioTransaction[] held = [Row(ticker, "2024-01-02", assetClass: "Renda Fixa") with { YieldCurve = new("pct_cdi", 100) }];

        Assert.Equal(["2024-01", "2024-02", "2024-03"], Estimated("2024-03-31", held));
        // The month it opened needs only its close. A close alone does not prove the next month.
        Assert.Equal(["2024-02", "2024-03"], Estimated("2024-03-31", held, Mark("2024-01-31")));
        Assert.Empty(Estimated("2024-03-31", held, Mark("2024-01-31"), Mark("2024-02-29"), Mark("2024-03-28")));
        // A statement in the middle of the month closes nothing.
        Assert.Contains("2024-02", Estimated("2024-03-31", held, Mark("2024-01-31"), Mark("2024-02-15")));
        // The month in course has not closed.
        Assert.Equal(["2024-02"], Estimated("2024-02-20", held, Mark("2024-01-31"), Mark("2024-02-20")));
        // Redeemed in full, the money that left is the close.
        Assert.Empty(Estimated("2024-02-29", [.. held, held[0] with { Id = "out", Date = "2024-02-15", Type = "Retirada", TotalBrl = 5000 }],
            Mark("2024-01-31")));
    }

    [Fact]
    public void AContractCountsOnceAMonth()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("OTHER3", [D("2024-01-02")]),
            HistoricalDailyCdiPct: Business("2024-01-02", "2024-02-29").ToDictionary(d => d, _ => 0.05));
        PortfolioTransaction Paper(string ticker) => Row(ticker, "2024-01-02", assetClass: "Renda Fixa") with { YieldCurve = new("pct_cdi", 100) };
        Assert.All(Daily("2024-02-29", market, Paper("LF-X"), Paper("LF-Y")).Months, m => Assert.Equal(2, m.Estimates["contract_curve"]));
    }

    [Fact]
    public void ThePaymentsOfTheFileAreAnEstimateOnlyWhereTheTwoSourcesDiffer()
    {
        ConsolidatedDividendEntry Paid(string id, string day, double net) =>
            new(id, day, day, "AAAA3", "Ações BR", "Dividendo", 10, net / 10, "BRL", 1, net, "s", "s");
        var book = NoIncome with { Entries = [Paid("a", "2024-01-15", 10), Paid("b", "2024-02-15", 10), Paid("c", "2024-02-26", 7)] };
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("AAAA3", Business("2024-01-02", "2024-03-28")),
            CorporateDividendsByTicker: Events("AAAA3"),
            InvestorPayments: new(Owner, D("2024-01-01"), D("2024-03-31"), [Paid("x", "2024-01-15", 10), Paid("y", "2024-02-15", 20)]));
        var months = DailyTwr.Build([Row("AAAA3", "2024-01-02")], D("2024-03-31"), market, book)!.Months;

        // January agrees and March has no payment on either side.
        Assert.Equal([1, 0, 1], months.Select(m => m.Evidence.GetValueOrDefault("investidor10_payments")));
        // February has one of another value and one that only the book knows.
        Assert.Equal([0, 2, 0], months.Select(m => m.Estimates.GetValueOrDefault("investidor10_payments")));
        Assert.Equal(["verified", "estimated", "verified"], months.Select(m => m.Quality));
    }

    [Fact]
    public void LastPtaxDateIsTheEndOfTheSeriesAndNotTheLastPurchase()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("SYNX", [D("2024-01-10")]),
            DailyPtaxSales: Range("2024-01-02", "2024-02-20").ToDictionary(d => d, d => d == D("2024-02-15") ? double.NaN : 5d));
        var row = Row("SYNX", "2024-01-10", assetClass: "Stocks EUA", currency: "USD");
        Assert.Equal(D("2024-02-20"), Daily("2024-02-27", market, row).LastPtaxDate);
        Assert.Equal(D("2024-02-14"), Daily("2024-02-15", market, row).LastPtaxDate);
        Assert.Null(Daily("2024-02-15", market with { DailyPtaxSales = null }, Row("AAAA3", "2024-01-10")).LastPtaxDate);
    }

    static ConsolidationMarketContext Monthly(string assetClass, params HistoricalDividendEvent[] events) => new(
        MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>
        { ["SYNX"] = Enumerable.Range(1, 6).ToDictionary(m => $"2024-{m:D2}", _ => 10d) },
        CorporateDividendsByTicker: Events("SYNX", events), RawCloseBasis: true,
        MonthlyUsdBrl: assetClass == "Stocks EUA" ? Enumerable.Range(1, 6).ToDictionary(m => $"2024-{m:D2}", _ => 5d) : null,
        DailyPtaxSales: Range("2024-01-01", "2024-06-30").ToDictionary(d => d, _ => 5d));

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "tax")]
    public void OnlyARateAboveZeroIsAnEstimatedTax(bool jcp, string? expected)
    {
        var paid = new HistoricalDividendEvent(D("2024-02-05"), 0.5, "BRL", jcp, D("2024-02-20"), "b3", EventId: "e", RecordDate: D("2024-02-02"));
        var report = Report("2024-03-31", Monthly("", paid), Row("SYNX", "2024-01-02"));
        var february = report.Instruments.Single().Points[1].Input;
        Assert.Equal((null, expected), (february.Gap, february.Estimate));
        Assert.Equal(expected != null, report.ManagementScope!.Months[1].Estimates.ContainsKey("tax"));
    }

    [Fact]
    public void PtaxLabelsOnlyTheMonthOfTheConvertedPurchase()
    {
        var report = Report("2024-04-30", Monthly("Stocks EUA"), Row("SYNX", "2024-01-10", assetClass: "Stocks EUA", currency: "USD"),
            Row("SYNX", "2024-03-11", assetClass: "Stocks EUA", currency: "USD"));
        Assert.Equal(["ptax", null, "ptax", null], report.Instruments.Single().Points.Select(p => p.Input.Estimate));
        Assert.Equal([true, false, true, false], report.ManagementScope!.Months.Select(m => m.Estimates.ContainsKey("ptax")));
    }

    [Fact]
    public void AClosedPositionIsNotAnEstimate()
    {
        var market = Monthly("") with { MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>() };
        // The split the feed never explained leaves the last month without a basis, and with nothing held.
        var series = ObservedReturns.Link("instrument", "SYNX", [new("2024-01", 0, 0, 0, 0, 0, null, "missing_close", "closed")]);
        Assert.Equal(new ManagementBalance(0, null), ManagementBalances.Resolve(series, [], market)["2024-01"]);
    }

    [Fact]
    public void AProofOfIncomeIsEvidenceInEveryManagementView()
    {
        // A FII whose coverage nobody declares, with one month documented.
        var paid = new HistoricalDividendEvent(D("2024-02-05"), 1, "BRL", false, D("2024-02-20"), "b3", EventId: "e", RecordDate: D("2024-02-02"));
        var market = Monthly("", paid) with
        {
            IncomeUnavailable = new HashSet<string> { "SYNX" },
            RawCloseBasis = false,
            EstimatedMonths = new Dictionary<(string, string), CorroboratedMonth>
            {
                // The documented close is not the one of the series, so only the income is proven.
                [("SYNX", "2024-02")] = new("SYNX", "BRSYNXCTF000", "2024-02", [new("2024-02-02", "2024-02-20", 1, "e")], 11, "20240229")
            }
        };
        var row = Row("SYNX", "2024-01-02", assetClass: "FIIs");
        var position = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, Owner, [row], marketContext: market);
        var scope = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [row], position, D("2024-03-31"), market)
            .Returns!.ManagementScope!;
        Assert.Equal(1, scope.Months[1].Evidence["income_proof"]);
        Assert.Equal(1, scope.Instruments.Single().Evidence["income_proof"]);
        Assert.Equal(1, scope.Classes.Single().Evidence["income_proof"]);
        Assert.Empty(scope.Months[0].Evidence);
        Assert.DoesNotContain("income_proof", scope.Months.SelectMany(m => m.Estimates.Keys)
            .Concat(scope.Instruments.Single().Estimates.Keys).Concat(scope.Classes.Single().Estimates.Keys));
    }

    [Fact]
    public void AStoredReportWithoutEvidenceReadsAsEmpty()
    {
        var market = new ConsolidationMarketContext(DailyBrlPrices: Prices("AAAA3", Business("2024-01-02", "2024-01-31")));
        var node = JsonSerializer.SerializeToNode(Daily("2024-01-31", market, Row("AAAA3", "2024-01-02")))!;
        Assert.True(node["Months"]![0]!.AsObject().Remove("Evidence"));
        Assert.Empty(node.Deserialize<DailyTwr>()!.Months[0].Evidence);
    }

    // ---- D2.4

    static List<ReturnPoint> Points(ConsolidationMarketContext market, params PortfolioTransaction[] rows) =>
        Report("2024-06-30", market, rows).Instruments.Single(s => s.Key == "SYNX").Points;

    [Fact]
    public void ARecordDateIsNeededOnlyWhileThePositionIsHeld()
    {
        HistoricalDividendEvent Undated(string ex) => new(D(ex), 0.5, "BRL", false, D(ex).AddDays(10), "b3", EventId: ex);
        PortfolioTransaction[] rows = [Row("SYNX", "2024-02-01"), Row("SYNX", "2024-04-30", type: "Venda")];
        // Before the purchase and after the full sale.
        Assert.DoesNotContain(Points(Monthly("", Undated("2023-11-10"), Undated("2024-06-03")), rows), p => p.Gap == "income_coverage");
        Assert.Contains(Points(Monthly("", Undated("2024-03-11")), rows), p => p.Gap == "income_coverage");
        // Whoever sells on the ex-date still has the right.
        Assert.Contains(Points(Monthly("", Undated("2024-04-30")), rows), p => p.Gap == "income_coverage");
    }

    [Fact]
    public void TheCoverageOfOneTickerDoesNotBlockTheOthers()
    {
        var market = Monthly("") with
        {
            CorporateDividendsByTicker = new Dictionary<string, List<HistoricalDividendEvent>> { ["SYNX"] = [], ["BBBB3"] = [] },
            IncomeUnavailable = new HashSet<string> { "BBBB3" }
        };
        PortfolioTransaction[] rows = [Row("SYNX", "2024-01-02"), Row("BBBB3", "2024-01-02")];
        Assert.All(Points(market, rows), p => Assert.Null(p.Gap));
        Assert.All(Points(market with { IncomeUnavailable = new HashSet<string> { "SYNX" } }, rows), p => Assert.Equal("income_coverage", p.Gap));
        // The same with coverage declared by month.
        var months = Enumerable.Range(1, 6).Select(m => $"2024-{m:D2}").ToHashSet();
        Assert.All(Points(market with { IncomeMonths = new Dictionary<string, IReadOnlySet<string>> { ["SYNX"] = months } }, rows), p => Assert.Null(p.Gap));
    }

    [Fact]
    public void ARightDatedByEvidenceDoesNotBlock()
    {
        var feed = new HistoricalDividendEvent(D("2024-03-11"), 0.5, "USD", Source: "yahoo", EventId: "feed");
        var row = Row("SYNX", "2024-01-02", assetClass: "Stocks EUA", currency: "USD");
        var market = Monthly("Stocks EUA", feed);
        Assert.All(Points(market, row), p => Assert.Equal("income_coverage", p.Gap));
        var dated = Points(market with { PaymentEvidence = [new("SYNX", D("2024-03-11"), D("2024-03-28"), 0.5, "USD")] }, row);
        Assert.All(dated, p => Assert.Null(p.Gap));
        Assert.Equal(17.5m, dated[2].Input.Income);
        // Another event of the ticker still without a date keeps the block.
        var two = Monthly("Stocks EUA", feed, feed with { ExDate = D("2024-05-10"), EventId = "next" }) with
        { PaymentEvidence = [new("SYNX", D("2024-03-11"), D("2024-03-28"), 0.5, "USD")] };
        Assert.Contains(Points(two, row), p => p.Gap == "income_coverage");
    }

    [Fact]
    public void AFeedTotalThatAnotherSourceSettledNeedsNoRecordDate()
    {
        var official = new HistoricalDividendEvent(D("2024-03-11"), 0.5, "BRL", false, D("2024-03-20"), "brapi", EventId: "brapi", RecordDate: D("2024-03-08"));
        var feed = new HistoricalDividendEvent(D("2024-03-11"), 0.5, "BRL", Source: "yahoo", EventId: "feed");
        Assert.All(Points(Monthly("", official, feed), Row("SYNX", "2024-01-02")), p => Assert.Null(p.Gap));
    }
}
