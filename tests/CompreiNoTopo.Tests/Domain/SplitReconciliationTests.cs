using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class SplitReconciliationTests
{
    private static readonly DateOnly End = new(2025, 12, 31);

    private static PortfolioTransaction Tx(string date, string type, double qty, double? factor = null) =>
        new(date + type, "u", date, "Negociação", type, "ABC3", "Ações BR", qty, 10, qty * 10, 0, "Confirmado", "",
            EventFactor: factor);

    private static HistoricalSplitEvent Market(string date, double factor) => new(DateOnly.Parse(date), factor);

    [Fact]
    public void EventsOutsideTheHoldingPeriodAreIgnored()
    {
        var before = SplitReconciliation.Resolve([Tx("2025-03-01", "Compra", 10)], [Market("2025-01-10", 2)], End);
        Assert.True(before.Reconciled);
        Assert.Empty(before.Pending);

        PortfolioTransaction[] reopened = [Tx("2025-01-02", "Compra", 10), Tx("2025-02-03", "Venda", 10), Tx("2025-06-02", "Compra", 4)];
        var idle = SplitReconciliation.Resolve(reopened, [Market("2025-04-01", 2), Market("2026-01-05", 3)], End);
        Assert.True(idle.Reconciled);
        Assert.Empty(idle.Pending);
        Assert.True(SplitReconciliation.Resolve(reopened, null, End).Reconciled);
        // The adjusted closes of the first holding period already carry the idle event.
        Assert.Equal((new DateOnly(2025, 4, 1), 2m), Assert.Single(idle.Later!));
        Assert.Empty(before.Later!);
    }

    [Fact]
    public void RepeatedMarketEventCountsOnceAndUnpostedEventsAreListed()
    {
        var plan = SplitReconciliation.Resolve(
            [Tx("2025-01-02", "Compra", 10), Tx("2025-03-06", "Desdobramento", 0, 20)],
            [Market("2025-03-03", 20), Market("2025-03-03", 20)], End);
        Assert.True(plan.Reconciled);
        Assert.Empty(plan.Missing!);
        var unposted = SplitReconciliation.Resolve([Tx("2025-01-02", "Compra", 10)], [Market("2025-03-03", 2)], End);
        Assert.Equal(new DateOnly(2025, 3, 3), Assert.Single(unposted.Missing!));
    }

    [Fact]
    public void LedgerEventOlderThanTheFeedRangeStandsWithItsOwnFactor()
    {
        PortfolioTransaction[] rows = [Tx("2014-01-02", "Compra", 10), Tx("2014-03-06", "Desdobramento", 0, 2),
            Tx("2025-03-06", "Desdobramento", 0, 3)];
        HistoricalSplitEvent[] market = [Market("2025-03-03", 3)];

        // Without the range, the old entry has no pair and nothing is certain.
        Assert.False(SplitReconciliation.Resolve(rows, market, End).Reconciled);

        var plan = SplitReconciliation.Resolve(rows, market, End, new DateOnly(2016, 1, 1));
        Assert.True(plan.Reconciled);
        Assert.Equal(new[] { (new DateOnly(2014, 3, 6), 2m), (new DateOnly(2025, 3, 6), 3m) }, plan.Pending);

        // An entry inside the range that the feed does not know is still a divergence.
        Assert.False(SplitReconciliation.Resolve(rows, [], End, new DateOnly(2016, 1, 1)).Reconciled);
    }

    [Fact]
    public void SplitIsMatchedByFactorAndKeepsTheLedgerDate()
    {
        var plan = SplitReconciliation.Resolve(
            [Tx("2025-01-02", "Compra", 10), Tx("2025-03-06", "Desdobramento", 0, 20)], [Market("2025-03-03", 20)], End);
        Assert.True(plan.Reconciled);
        Assert.Equal((new DateOnly(2025, 3, 6), 20m), Assert.Single(plan.Pending));
    }

    [Fact]
    public void BonusSharesTolerateRoundingAndLateCredit()
    {
        var plan = SplitReconciliation.Resolve(
            [Tx("2025-01-02", "Compra", 110), Tx("2025-04-12", "Bonificação", 5)], [Market("2025-03-03", 1.05)], End);
        Assert.True(plan.Reconciled);
        Assert.Equal((new DateOnly(2025, 4, 12), 1.05m), Assert.Single(plan.Pending));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(0.1)]
    public void ReverseSplitAcceptsBothLedgerConventions(double factor)
    {
        var plan = SplitReconciliation.Resolve(
            [Tx("2025-01-02", "Compra", 100), Tx("2025-03-03", "Grupamento", 0, factor)], [Market("2025-03-03", 0.1)], End);
        Assert.True(plan.Reconciled);
        Assert.Equal(0.1m, Assert.Single(plan.Pending).Factor);
    }

    [Fact]
    public void UnmatchedEventsOnEitherSideAreNotReconciled()
    {
        var buy = Tx("2025-01-02", "Compra", 10);
        Assert.False(SplitReconciliation.Resolve([buy], [Market("2025-03-03", 2)], End).Reconciled);
        Assert.False(SplitReconciliation.Resolve([buy, Tx("2025-03-03", "Desdobramento", 0, 2)], [], End).Reconciled);
        Assert.False(SplitReconciliation.Resolve([buy, Tx("2025-03-03", "Desdobramento", 0, 3)],
            [Market("2025-03-03", 2)], End).Reconciled);
        // Outside the credit window.
        Assert.False(SplitReconciliation.Resolve([buy, Tx("2025-06-03", "Desdobramento", 0, 2)],
            [Market("2025-03-03", 2)], End).Reconciled);
    }
}
