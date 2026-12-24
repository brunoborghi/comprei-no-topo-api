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
        Assert.Equal((0m, "income_review"), service.Resolve("TEST11", Input with { Month = "2026-03" }));
        Assert.Equal(5m, service.Resolve("TEST11", Input with { Income = 5 }).Amount);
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
