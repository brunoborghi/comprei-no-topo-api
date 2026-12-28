using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementIncomeTests
{
    private static readonly ReturnInput Input = new("2026-04", 100, 100, 0, 0, null, null, "income_coverage", "close");
    private static readonly ConsolidatedDividendEntry Entry = new("tx", "2026-04-10", "2026-03-23", "TEST11",
        "FIIs", "Rendimento", 10, 1, "BRL", 1, 10, "manual", "");
    private static readonly IncomeRight Right = new("evt", "1", 1, "TEST11", "Rendimento", "market", null,
        "2026-03-20", "2026-03-23", "2026-04-10", 10, 1, 10, 0, 0, 10, "BRL", 1, null, null, 10,
        "linked", "tx", null, false);

    private static ManagementIncome Service(List<ConsolidatedDividendEntry> payments, List<IncomeRight>? rights,
        ConsolidationMarketContext? market = null) =>
        new(new(0, 0, 0, 0, 0, [], [], payments, IncomeBook: rights == null ? null :
            new("1", "", "2026-04-20", false, "", rights)), market, new(2026, 4, 20));

    [Fact]
    public void ScopeReviewAndExcludePendingOrFuturePayments()
    {
        var service = Service([Entry, Entry, Entry with { Status = "A Receber", Id = "pending" },
            Entry with { Date = "2026-04-21", Id = "future" }], [Right,
            Right with { Status = "missing_payment", PaymentDate = null, EventId = "other" }]);
        Assert.Equal((10m, "known_payments_only"), service.Resolve("TEST11", Input));
        // The right without a payment date is the linked one read from another source.
        Assert.Equal((0m, "known_payments_only"), service.Resolve("TEST11", Input with { Month = "2026-03" }));
        Assert.Equal(5m, service.Resolve("TEST11", Input with { Income = 5 }).Amount);
    }

    private static readonly IncomeRight Announced = Right with
    {
        EventId = "feed",
        Source = "yahoo",
        Status = "missing_payment",
        PaymentDate = null,
        TransactionId = null,
        RecordDate = "2026-02-12",
        ExDate = "2026-02-12",
        NetBrl = null
    };

    [Fact]
    public void RightWithoutPaymentDateCountsOnItsExDateAsAnEstimate()
    {
        var march = Input with { Month = "2026-02" };
        Assert.Equal((10m, "ex_date_income"), Service([], [Announced]).Resolve("TEST11", march));
        Assert.Equal((0m, "known_payments_only"), Service([], [Announced]).Resolve("TEST11", Input));

        // In dollars: net of the withholding the book already applied, at the official rate of the ex-date.
        var usd = Announced with { Currency = "USD", GrossNative = 10, WithholdingNative = 3, NetNative = 7, Fx = null };
        var market = new ConsolidationMarketContext(DailyPtaxSales: new Dictionary<DateOnly, double> { [new(2026, 2, 12)] = 5 });
        Assert.Equal((35m, "ex_date_income"), Service([], [usd], market).Resolve("TEST11", march));
        Assert.Equal((0m, "income_review"), Service([], [usd]).Resolve("TEST11", march));
        Assert.Equal((0m, "income_review"), Service([], [Announced with { NetNative = double.NaN }]).Resolve("TEST11", march));
    }

    [Fact]
    public void TheSameDistributionIsNotCountedTwice()
    {
        var march = Input with { Month = "2026-02" };
        // An official right of the same date and unit value, paid in another month.
        var official = Right with { Status = "paid", TransactionId = null, RecordDate = "2026-02-10", ExDate = "2026-02-11" };
        Assert.Equal((0m, "known_payments_only"), Service([], [Announced, official]).Resolve("TEST11", march));
        // A different distribution: far in time, or of another value.
        Assert.Equal((10m, "ex_date_income"),
            Service([], [Announced, official with { RecordDate = "2026-01-10", ExDate = "2026-01-11" }]).Resolve("TEST11", march));
        // The feed adjusts its unit for later quantity events, so a larger official unit is the same money.
        Assert.Equal((0m, "known_payments_only"),
            Service([], [Announced, official with { UnitNative = 1.2 }]).Resolve("TEST11", march));
        // The feed publishes one total for a distribution the official source splits in installments.
        var first = official with { Installment = "1", UnitNative = 0.45, Type = "JCP", PaymentDate = "2026-05-20" };
        var second = official with { Installment = "2", UnitNative = 0.4, PaymentDate = "2026-06-20" };
        var third = official with { Installment = "3", UnitNative = 0.15, Type = "JCP", PaymentDate = "2026-06-20" };
        Assert.Equal((0m, "known_payments_only"),
            Service([], [Announced, first, second, third]).Resolve("TEST11", march));
        // An installment the official source does not have yet: only what is missing is estimated.
        Assert.Equal((4m, "ex_date_income"), Service([], [Announced, first, third]).Resolve("TEST11", march));

        // A receipt typed by hand after the ex-date, net of tax.
        var typed = Entry with { Id = "typed", ExDate = "", Date = "2026-02-27", NetTotalBrl = 8.5 };
        Assert.Equal((8.5m, "known_payments_only"), Service([typed], [Announced]).Resolve("TEST11", march));
        Assert.Equal((13m, "ex_date_income"),
            Service([typed with { NetTotalBrl = 3 }], [Announced]).Resolve("TEST11", march));
    }

    [Fact]
    public void OfficialEvidenceDoesNotDuplicateLinkedPayment()
    {
        var proof = new CorroboratedMonth("TEST11", "isin", Input.Month,
            [new(Right.RecordDate, Right.PaymentDate!, 1, "evt")], 10, "2026-04-15");
        var market = new ConsolidationMarketContext(EstimatedMonths:
            new Dictionary<(string, string), CorroboratedMonth> { [("TEST11", Input.Month)] = proof });
        Assert.Equal((10m, "income_proof"), Service([Entry], [Right], market).Resolve("TEST11", Input));
        Assert.Equal((0m, "known_payments_only"), Service([], [Right], market).Resolve("TEST11", Input));
    }

    [Fact]
    public void UsesReceiptsBeyondPresentationLimitAndKeepsOtherMonthsIndependent()
    {
        var receipts = Enumerable.Range(1, 500).Select(i => Entry with { Id = $"p{i}", Date = "2026-04-19" })
            .Append(Entry with { Date = "2026-03-01" }).ToList();
        var service = Service(receipts, [Right with { Status = "review" }]);
        Assert.Equal((5000m, "income_review"), service.Resolve("TEST11", Input));
        Assert.Equal((10m, "known_payments_only"), service.Resolve("TEST11", Input with { Month = "2026-03" }));
    }

    [Fact]
    public void MissingFxUsesPaymentDayPtaxUnlessCashAlreadyPresent()
    {
        var fx = Right with { Status = "missing_fx", Currency = "USD", NetBrl = null, TransactionId = null, Fx = null };
        var market = new ConsolidationMarketContext(DailyPtaxSales:
            new Dictionary<DateOnly, double> { [new(2026, 4, 10)] = 5 });
        Assert.Equal((50m, "income_ptax"), Service([], [fx], market).Resolve("TEST11", Input));
        Assert.Equal((10m, "income_review"), Service([Entry], [fx], market).Resolve("TEST11", Input));
        Assert.Equal((0m, "income_review"), Service([], [fx]).Resolve("TEST11", Input));
    }

    [Fact]
    public void MissingBookAndConflictsRemainUnavailable()
    {
        Assert.Null(Service([], null).Resolve("TEST11", Input).Amount);
        Assert.Null(Service([Entry, Entry with { NetTotalBrl = 20 }], []).Resolve("TEST11", Input).Amount);
    }
}
