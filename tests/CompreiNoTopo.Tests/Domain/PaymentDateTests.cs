using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class PaymentDateTests
{
    private static readonly DateOnly Ex = new(2024, 2, 9);
    private static readonly DateOnly End = new(2024, 6, 28);

    private static PortfolioTransaction Tx(string id, string day, string type, double amount = 100, string? external = null) =>
        new(id, "u", day, "Negociação", type, "TEST", "Stocks EUA", type == "Compra" ? 10 : null, type == "Compra" ? 10 : null,
            amount, 0, "Confirmado", "", type == "Compra" ? "USD" : "BRL", ExternalId: external);
    private static readonly PortfolioTransaction Buy = Tx("buy", "2024-01-02", "Compra");

    // Ten units at 1: gross 10, net 7 after the estimated withholding.
    private static HistoricalDividendEvent Feed(DateOnly ex, double unit = 1, string id = "feed", string currency = "USD") =>
        new(ex, unit, currency, Source: "yahoo", EventId: id, RecordDate: ex);
    private static PaymentEvidence Document(int eligible = 0, double rate = 1, int pay = 20, string ticker = "TEST", string currency = "USD") =>
        new(ticker, Ex.AddDays(eligible), Ex.AddDays(pay), rate, currency);
    private static TwrPayments Reference(params (string Day, double Net)[] rows) => new("u", new(2024, 1, 1), End,
        rows.Select((r, i) => new ConsolidatedDividendEntry($"p{i}", r.Day, "", "TEST", "", "Rendimento", 0, 0, "BRL", 1, r.Net,
            "file", "")).ToArray());

    private static ConsolidationMarketContext Market(HistoricalDividendEvent[] events, PaymentEvidence[]? documents = null,
        TwrPayments? reference = null) => new(AsOfDate: End,
        CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["TEST"] = [.. events] },
        MonthlyUsdBrl: new Dictionary<string, double> { ["2024-02"] = 5, ["2024-03"] = 6, ["2024-04"] = 6, ["2024-05"] = 6 },
        DailyPtaxSales: new Dictionary<DateOnly, double> { [Ex] = 5 }, InvestorPayments: reference, PaymentEvidence: documents);
    private static DividendsConsolidatedSummary Build(ConsolidationMarketContext market, params PortfolioTransaction[] extra) =>
        PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary([Buy, .. extra], [], End, market);
    private static (string, string?, string?) State(IncomeRight r) => (r.Status, r.PaymentDate, r.PaymentDateSource);
    private static (decimal? Amount, string? Estimate) Month(DividendsConsolidatedSummary book, ConsolidationMarketContext market, string month) =>
        new ManagementIncome(book, market, End).Resolve("TEST", new(month, 100, 100, 0, 0, null, null, null, "close"));

    [Fact]
    public void DocumentedPaymentDatesTheRightAndCountsOnlyInItsMonth()
    {
        var market = Market([Feed(Ex)], [Document(), Document(ticker: "OTHER", pay: 3)], Reference(("2024-02-20", 35)));
        var book = Build(market);
        var right = Assert.Single(book.IncomeBook!.Rights);
        Assert.Equal(("paid", "2024-02-29", "payment_date_evidence"), State(right));
        Assert.Equal((10.0, 7.0, 5.0, "2024-02", 35.0), (right.GrossNative, right.NetNative, right.Fx, right.FxMonth, right.NetBrl));
        Assert.True(right.EstimatedTax);
        Assert.True(book.IncomeBook.Complete);

        // In the month after the ex-date: the FX of the payment month, and nothing left on the ex-date.
        market = Market([Feed(Ex)], [Document(pay: 25)]);
        book = Build(market);
        Assert.Equal(42, book.TotalAllTimeBrl);
        Assert.Equal(("2024-03", 42.0), (Assert.Single(book.MonthlySeries).Month, book.MonthlySeries[0].TotalBrl));
        Assert.Equal((0m, "known_payments_only"), Month(book, market, "2024-02"));
        Assert.Equal((42m, "known_payments_only"), Month(book, market, "2024-03"));

        // Without the document the estimate of today stays.
        market = Market([Feed(Ex)]);
        book = Build(market);
        Assert.Equal((35m, "ex_date_income"), Month(book, market, "2024-02"));
        Assert.Equal(0, book.TotalAllTimeBrl);
    }

    [Theory]
    [InlineData(5, 1.02, "USD", "paid")]
    [InlineData(-5, 0.985, "USD", "paid")]
    [InlineData(6, 1, "USD", "missing_payment")]
    [InlineData(-6, 1, "USD", "missing_payment")]
    [InlineData(0, 1.03, "USD", "missing_payment")]
    [InlineData(0, 0.97, "USD", "missing_payment")]
    [InlineData(0, 1, "BRL", "missing_payment")]
    public void ADocumentOfAnotherDistributionDoesNotMatch(int eligible, double rate, string currency, string status) =>
        Assert.Equal(status, Assert.Single(Build(Market([Feed(Ex)], [Document(eligible, rate, currency: currency)])).IncomeBook!.Rights).Status);

    [Fact]
    public void APaymentAfterTheEndIsUpcoming()
    {
        var market = Market([Feed(new(2024, 6, 20), currency: "BRL")],
            [new("TEST", new(2024, 6, 20), new(2024, 7, 10), 1, "BRL")]);
        var book = Build(market);
        Assert.Equal(("upcoming", "2024-07-10", "payment_date_evidence"), State(Assert.Single(book.IncomeBook!.Rights)));
        Assert.Equal((0.0, 10.0), (book.TotalAllTimeBrl, book.UpcomingTotalBrl));
    }

    [Fact]
    public void OneDocumentDatesOneRight()
    {
        var rights = Build(Market([Feed(Ex.AddDays(3), id: "far"), Feed(Ex, id: "near")], [Document()])).IncomeBook!.Rights;
        Assert.Equal("near", Assert.Single(rights, r => r.Status == "paid").EventId);
        Assert.Equal("far", Assert.Single(rights, r => r.Status == "missing_payment").EventId);
    }

    [Fact]
    public void ReferenceGivesOnlyTheDate()
    {
        // The receipt says 45. The right keeps its own 7 dollars at the FX of the payment month.
        var market = Market([Feed(Ex)], [], Reference(("2024-03-15", 45)));
        var book = Build(market);
        var right = Assert.Single(book.IncomeBook!.Rights);
        Assert.Equal(("paid", "2024-03-15", "reference_payment_date"), State(right));
        Assert.Equal(42, right.NetBrl);
        Assert.Equal(42, book.TotalAllTimeBrl);
        Assert.Equal((0m, "known_payments_only"), Month(book, market, "2024-02"));
        Assert.Equal((42m, "known_payments_only"), Month(book, market, "2024-03"));
    }

    [Theory]
    [InlineData("2024-02-09", 35, true)]
    [InlineData("2024-05-09", 42, true)]
    [InlineData("2024-05-10", 42, false)]
    [InlineData("2024-02-08", 35, false)]
    [InlineData("2024-03-15", 41, false)]
    [InlineData("2024-03-15", 62, false)]
    public void ReferenceMustBeInTheWindowAndInTheRange(string day, double net, bool dated)
    {
        var right = Assert.Single(Build(Market([Feed(Ex)], null, Reference((day, net)))).IncomeBook!.Rights);
        Assert.Equal(dated ? ("paid", day, "reference_payment_date") : ("missing_payment", null, null), State(right));
    }

    [Fact]
    public void ReferenceOfAnotherOwnerOrUncoveredTickerIsNotRead()
    {
        var reference = Reference(("2024-03-15", 42));
        foreach (var other in new[] { reference with { OwnerId = "x" }, reference with { CoveredSymbols = new HashSet<string> { "OTHER" } } })
            Assert.Equal("missing_payment", Assert.Single(Build(Market([Feed(Ex)], null, other)).IncomeBook!.Rights).Status);
    }

    [Fact]
    public void OneReferencePaymentDatesOneRightTheNearest()
    {
        HistoricalDividendEvent[] events = [Feed(Ex, id: "first"), Feed(Ex.AddDays(30), id: "second")];
        foreach (var list in new[] { events, [.. events.Reverse()] })
        {
            var rights = Build(Market(list, null, Reference(("2024-03-20", 42)))).IncomeBook!.Rights;
            Assert.Equal(("paid", "2024-03-20", "reference_payment_date"), State(Assert.Single(rights, r => r.EventId == "second")));
            Assert.Equal("missing_payment", Assert.Single(rights, r => r.EventId == "first").Status);
        }
        // A right that already has a date keeps its own receipt.
        events[1] = events[1] with { PaymentDate = new(2024, 3, 21), Source = "b3" };
        var kept = Build(Market(events, null, Reference(("2024-03-20", 42)))).IncomeBook!.Rights;
        Assert.Equal(("paid", "2024-03-21", null), State(Assert.Single(kept, r => r.EventId == "second")));
        Assert.Equal("missing_payment", Assert.Single(kept, r => r.EventId == "first").Status);
    }

    [Fact]
    public void AReceiptTypedByHandIsNotAddedToTheDatedRight()
    {
        var market = Market([Feed(Ex)], [Document(pay: 25)]);
        // Near the value: the right stays as it was, and the receipt is the only cash of the book.
        var near = Build(market, Tx("typed", "2024-03-05", "Dividendo", 40));
        Assert.Equal(("missing_payment", null, null), State(Assert.Single(near.IncomeBook!.Rights)));
        Assert.Equal(40, near.TotalAllTimeBrl);
        // The exact value on the exact day links, as any dated right does.
        var exact = Build(market, Tx("typed", "2024-03-05", "Dividendo", 42));
        Assert.Equal("linked", Assert.Single(exact.IncomeBook!.Rights).Status);
        Assert.Equal(42, exact.TotalAllTimeBrl);
        // Another amount is other money.
        Assert.Equal(52, Build(market, Tx("typed", "2024-03-05", "Dividendo", 10)).TotalAllTimeBrl);
    }

    [Fact]
    public void DailyPaymentsAndAssetTotalDoNotCountTheDatedRightTwice()
    {
        var reference = Reference(("2024-03-15", 45));
        var market = Market([Feed(Ex)], null, reference);
        var selected = reference.Select("u", Build(market));
        Assert.Equal(45, Assert.Single(selected.Entries).NetTotalBrl);
        double Total(ConsolidationMarketContext context) => PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u",
            [Buy], new Dictionary<string, PortfolioAsset>(), context).Single().TotalDividendsBrl ?? 0;
        Assert.Equal(35, Total(market));
        Assert.Equal(Total(Market([Feed(Ex)])), Total(market));
    }
}
