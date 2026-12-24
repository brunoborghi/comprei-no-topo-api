using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;
namespace CompreiNoTopo.Tests.Domain;

public class FireReferenceTests
{
    private static readonly IncomeRight Paid = new("e", "1", 1, "TEST11", "income", "fixture", null, "2025-12-01", "2025-12-02", "2025-12-10",
        10, 1, 10, 0, 0, 10, "BRL", 1, null, null, 10, "paid", null, null, false);
    private static IncomeBook Book(params IncomeRight[] rights) => new("income.v1", "2024-12-31", "2025-12-31", true, "announced", rights.ToList());

    [Fact]
    public void NonFiniteFxDoesNotHideValidPayments()
    {
        var result = FireReference.ReadIncome(Book(Paid, Paid with
            { EventId = "foreign", Currency = "USD", Fx = double.PositiveInfinity, FxSource = "fixture" }))!;
        Assert.False(result.Complete);
        Assert.Equal(1, result.Unresolved);
        Assert.Equal(10, result.ReceivedBrl);
        Assert.Empty(result.FxReferences);
    }

    [Fact]
    public void LastMonthPurchaseNeverRepricesPastRights()
    {
        var book = Book(Paid, Paid with { EventId = "later", Status = "upcoming", PaymentDate = "2026-01-10", NetBrl = 7 },
            Paid with { EventId = "old", PaymentDate = "2024-12-31" });
        var dividends = new DividendsConsolidatedSummary(999, 999, 999, 0, 999, [], [], [], IncomeBook: book);
        var summary = new PortfolioConsolidatedSummary(1000, 1000, 0, 0, null, [], "2025-12-31", DividendsSummary: dividends);
        var snapshot = new PortfolioSnapshot("test", [new("id", "test", "TEST11", "F", "FIIs", "s", "BRL", 100, 10, 10, 1, 1000, 1000)], [], [], [], [], new(), "2025-12-31", summary);
        var projected = FireReference.Attach(snapshot);
        Assert.Equal(10, projected.Fire!.Income!.ReceivedBrl);
        Assert.Equal(7, projected.Fire.Income.AnnouncedBrl);
        Assert.Equal(1, projected.Fire.Income.PaidCount);
        Assert.Equal(snapshot, FireReference.Attach(projected, false));
        Assert.Null(snapshot.Fire);
    }

    [Fact]
    public void MissingIsNotZero()
    {
        Assert.Equal(0, FireReference.ReadIncome(Book())!.ReceivedBrl);
        Assert.Null(FireReference.ReadIncome(Book() with { Complete = false })!.ReceivedBrl);
        Assert.Null(FireReference.ReadIncome(Book(Paid, Paid))!.ReceivedBrl);
        Assert.Null(FireReference.ReadIncome(Book(Paid with { Currency = "USD", Fx = null }))!.ReceivedBrl);
        var partial = FireReference.ReadIncome(Book(Paid, Paid with { EventId = "x", Status = "review" }))!;
        Assert.False(partial.Complete);
        Assert.Equal(10, partial.ReceivedBrl);
        Assert.Equal(1, partial.Unresolved);
    }

    [Fact]
    public void GoalIsReadOnlyAndVersioned()
    {
        Dictionary<string, object> data = new() { ["revision"] = 7L, ["monthlyIncomeBrl"] = 5000L, ["swrPct"] = 5d };
        Assert.Equal(new FireGoal(5000, 5, 7), FireReference.ReadGoal(data));
        data["revision"] = 0L;
        Assert.Null(FireReference.ReadGoal(data));
        data["revision"] = 1L;
        data["swrPct"] = double.NaN;
        Assert.Null(FireReference.ReadGoal(data));
    }
}