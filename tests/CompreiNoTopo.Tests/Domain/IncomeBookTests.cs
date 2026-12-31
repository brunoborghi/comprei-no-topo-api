using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class IncomeBookTests
{
    static readonly DateOnly Ex = new(2024, 2, 28);
    static PortfolioTransaction Tx(string id, string day, string type, double amount = 17, string? external = null) =>
        new(id, "u", day, "Renda", type, "TEST3", "Ações BR", 10, 2, amount, 0, "Confirmado", "", ExternalId: external);
    static HistoricalDividendEvent Ev(string part = "1") => new(Ex, 2, "BRL", PaymentDate: Ex.AddDays(5), EventId: "abc",
        Installment: part, WithholdingNative: 3, Announcement: Ex.AddDays(-4), RecordDate: Ex);
    static DividendsConsolidatedSummary Build(HistoricalDividendEvent[] events, params PortfolioTransaction[] extra) =>
        PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(
            [Tx("buy", "2024-01-01", "Compra"), Tx("sell", "2024-02-29", "Venda"), .. extra], [], new(2024, 4, 30),
            new(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", [.. events] } }));
    [Fact]
    public void SoldBeforePaymentAndManualMatchOnlyOneInstallment()
    {
        var result = Build([Ev(), Ev("2") with { PaymentDate = Ex.AddDays(10) }, Ev()],
            Tx("m", "2024-03-04", "Dividendo", 17, "abc#1"));
        Assert.Equal(34, result.TotalAllTimeBrl);
        Assert.Equal(2, result.Entries.Count);
        var rights = result.IncomeBook!.Rights;
        Assert.Equal(2, rights.Count);
        var linked = Assert.Single(rights, r => r.Status == "linked");
        Assert.Equal("m", linked.TransactionId);
        Assert.Equal(10, linked.Quantity);
        Assert.Equal(20, linked.GrossNative);
        Assert.Equal(17, linked.NetNative);
        Assert.Equal(3, linked.WithholdingNative);
    }
    [Fact]
    public void FeedTotalOfASettledDistributionIsNotAMissingPayment()
    {
        var feed = new HistoricalDividendEvent(Ex.AddDays(1), 2, "BRL", Source: "yahoo", EventId: "feed");
        var result = Build([Ev() with { Source = "b3" }, feed]);
        var right = Assert.Single(result.IncomeBook!.Rights);
        Assert.Equal(("paid", "b3"), (right.Status, right.Source));
        Assert.Equal(17, result.TotalAllTimeBrl);

        // The asset total reads the same events.
        PortfolioTransaction[] ledger = [Tx("buy", "2024-01-01", "Compra")];
        var metrics = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(ledger, 30, 20, 1, false, new(2024, 4, 30),
            corporateDividends: [Ev() with { Source = "b3", WithholdingNative = null }, feed], assetClass: "Ações BR", ticker: "TEST3");
        Assert.Equal(20, metrics.TotalDividendsBrl);
    }
    [Fact]
    public void TheRecordDateOfTheProviderOnlySaysThatTheIncomeIsCovered()
    {
        // The feed is five days away: still inside the window that settles its total.
        var feed = new HistoricalDividendEvent(Ex.AddDays(5), 2, "BRL", Source: "yahoo", EventId: "feed", RecordDate: Ex.AddDays(5));
        var before = Build([Ev() with { Source = "brapi", RecordDate = null }, feed]);
        var after = Build([Ev() with { Source = "brapi" }, feed]);
        Assert.Equal(before.IncomeBook!.Rights, after.IncomeBook!.Rights);
        Assert.Equal("brapi", Assert.Single(after.IncomeBook.Rights).Source);
        Assert.Equal(before.TotalAllTimeBrl, after.TotalAllTimeBrl);
        Assert.False(before.IncomeBook.Complete);
        Assert.True(after.IncomeBook.Complete);
    }
    static HistoricalDividendEvent Twin(int days) => new(Ex, 0.5, "BRL", PaymentDate: Ex.AddDays(days), Source: "brapi",
        EventId: "abc", RecordDate: Ex);
    [Fact]
    public void EqualInstallmentsAreTwoPaidRightsAndSettleTheFeedTotal()
    {
        HistoricalDividendEvent[] events = [Twin(5), Twin(35), new(Ex.AddDays(1), 1, "BRL", Source: "yahoo", EventId: "feed")];
        var result = Build(events);
        var rights = result.IncomeBook!.Rights;
        Assert.Equal(2, rights.Count);
        Assert.All(rights, r => Assert.Equal(("paid", 5.0), (r.Status, r.NetNative)));
        Assert.Equal(["1", "2"], rights.Select(r => r.Installment).Order());
        Assert.Equal(10, result.TotalAllTimeBrl);
        Assert.True(result.IncomeBook.Complete);

        // The other readers of the same events.
        var fire = FireReference.ReadIncome(result.IncomeBook)!;
        Assert.Equal((2, 0, 10.0), (fire.PaidCount, fire.Unresolved, fire.ReceivedBrl));
        var metrics = PortfolioProfitabilityEngine.ComputeListedAssetProfitability([Tx("buy", "2024-01-01", "Compra")],
            30, 20, 1, false, new(2024, 4, 30), corporateDividends: events, assetClass: "Ações BR", ticker: "TEST3");
        Assert.Equal(10, metrics.TotalDividendsBrl);

        // The class return sees the same money as one payment of the sum.
        double? ClassReturn(params HistoricalDividendEvent[] list) => PortfolioProfitabilityEngine.ComputeListedClassTwrPct("Ações BR",
            [Tx("buy", "2024-01-01", "Compra")], [], new(2024, 4, 30),
            new(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", [.. list] } },
                MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>
                {
                    { "TEST3", new Dictionary<string, double> { { "2024-01", 2 }, { "2024-02", 2 }, { "2024-03", 2 }, { "2024-04", 2 } } }
                }));
        Assert.NotNull(ClassReturn(events));
        Assert.Equal(ClassReturn(Twin(5) with { AmountPerShare = 1 }), ClassReturn(events));
        Assert.NotEqual(ClassReturn(Twin(5)), ClassReturn(events));
    }
    [Theory]
    [InlineData("abc")]
    [InlineData("abc#1")]
    public void SavedOverrideAndLinkStayOnTheFirstOfEqualInstallments(string key)
    {
        var events = new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", [Twin(5), Twin(35)] } };
        var overridden = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary([Tx("buy", "2024-01-01", "Compra")], [], new(2024, 4, 30),
            new(CorporateDividendsByTicker: events,
                IncomeOverrides: [new("override-1", "u", key, "TEST3", "dividend", "override", "2024-02-28", null, null, 19, null, null, null, "")]));
        Assert.Equal(24, overridden.TotalAllTimeBrl);
        var changed = Assert.Single(overridden.IncomeBook!.Rights, r => r.OverrideId == "override-1");
        Assert.Equal(("1", "2024-03-04"), (changed.Installment, changed.PaymentDate));

        var linked = Build([Twin(5), Twin(35)], Tx("m", "2024-03-04", "Dividendo", 5, key));
        Assert.Equal(10, linked.TotalAllTimeBrl);
        Assert.Equal("1", Assert.Single(linked.IncomeBook!.Rights, r => r.TransactionId == "m").Installment);
        Assert.Equal("paid", Assert.Single(linked.IncomeBook.Rights, r => r.Installment == "2").Status);
    }
    [Fact]
    public void MissingFxAndDateAreNotCash()
    {
        var result = Build([Ev() with { Currency = "USD" }, Ev("2") with { PaymentDate = null }]);
        Assert.False(result.IncomeBook!.Complete);
        Assert.Empty(result.Entries);
        Assert.Contains(result.IncomeBook.Rights, r => r.Status == "missing_fx" && r.NetBrl == null);
        Assert.Contains(result.IncomeBook.Rights, r => r.Status == "missing_payment");
    }
    [Fact]
    public void RevisionKindAndExplicitBrl()
    {
        var result = Build([Ev(), Ev() with { Revision = 2, AmountPerShare = 3 }, Ev() with { IsJcp = true }],
            Tx("m", "2024-03-10", "Dividendo", 100) with { Currency = "USD" });
        Assert.Equal(144, result.TotalAllTimeBrl);
        Assert.Equal(2, result.IncomeBook!.Rights.Count);
        Assert.Contains(result.IncomeBook.Rights, r => r.Revision == 2);
    }
    [Fact]
    public void OverrideIsAuditableAndManualRemainsWhenFeedDisabled()
    {
        var manual = Tx("manual", "2024-03-04", "Dividendo", 19, "abc#1");
        var rows = new[] { Tx("buy", "2024-01-01", "Compra"), manual };
        var ctx = new ConsolidationMarketContext(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", [Ev()] } },
            IncomeOverrides: [new("override-1", "u", "abc#1", "TEST3", "dividend", "override", "2024-02-28", null, null, 19, null, null, null, "")]);
        var day = new DateOnly(2024, 4, 30);
        var current = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(rows, [], day, ctx);
        var manualOnly = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(rows, [], day, null);
        Assert.Equal(19, current.TotalAllTimeBrl);
        Assert.Equal(19, manualOnly.TotalAllTimeBrl);
        Assert.Equal("override-1", Assert.Single(current.IncomeBook!.Rights).OverrideId);
        Assert.Equal("abc#1", manual.ExternalId);
    }

    [Fact]
    public void ExactPaymentMonthFxOnlyAndEstimatedCvm()
    {
        var day = new DateOnly(2024, 4, 30);
        var ctx = new ConsolidationMarketContext(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>>
            {{"TEST3",[Ev() with {Currency="USD"}, Ev("2") with {Source="cvm"}]}},
            MonthlyUsdBrl: new Dictionary<string, double> { { "2024-02", 4 }, { "2024-03", 5 } });
        var report = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary([Tx("a", "2024-01-01", "Compra")], [], day, ctx);
        Assert.Equal(85, report.TotalAllTimeBrl);
        Assert.Contains(report.IncomeBook!.Rights, r => r.FxMonth == "2024-03" && r.Fx == 5);
        Assert.Contains(report.IncomeBook.Rights, r => r.Status == "missing_payment");
    }

    [Fact]
    public void UnresolvedRightsCoverTheWholeHistoryBeyondTheCut()
    {
        var day = new DateOnly(2024, 4, 30);
        var start = new DateOnly(2022, 1, 3);
        var events = Enumerable.Range(1, 520).Select(i => new HistoricalDividendEvent(start.AddDays(i), 1, "BRL",
            PaymentDate: start.AddDays(i + 2), Source: "b3", EventId: $"e{i}", RecordDate: start.AddDays(i))).ToList();
        events.Add(new(start, 1, "BRL", Source: "b3", EventId: "old", RecordDate: start));
        events.Add(new(start, 1, "USD", PaymentDate: start.AddDays(1), Source: "b3", EventId: "fx", RecordDate: start));
        var market = new ConsolidationMarketContext(AsOfDate: day, CorporateDividendsByTicker:
            new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", events } });
        PortfolioTransaction[] rows = [Tx("buy", "2022-01-01", "Compra")];
        var book = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], day, market)
            .DividendsSummary!.IncomeBook!;
        Assert.Equal(500, book.Rights.Count);
        Assert.Equal(522, book.RightsTotal);
        Assert.DoesNotContain(book.Rights, r => r.EventId is "old" or "fx");
        Assert.Equal(["fx:missing_fx", "old:missing_payment"], book.Unresolved!.Select(r => $"{r.EventId}:{r.Status}").Order());
        Assert.False(book.Complete);
        Assert.Equal(2, FireReference.ReadIncome(book)!.Unresolved);

        // The same right in both lists counts once. A book saved before the field keeps the old count.
        var both = book with { Rights = [.. book.Rights.Skip(1), book.Unresolved![0]] };
        Assert.Equal(2, FireReference.ReadIncome(both)!.Unresolved);
        Assert.Equal(0, FireReference.ReadIncome(book with { Unresolved = null })!.Unresolved);
        var old = System.Text.Json.JsonSerializer.Deserialize<IncomeBook>(
            """{"Version":"income.v1","FromExclusive":"2023-04-30","Through":"2024-04-30","Complete":true,"ProjectionMethod":"announced","Rights":[]}""")!;
        Assert.Null(old.Unresolved);
        Assert.Null(old.RightsTotal);

        // The list itself is capped too.
        var open = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(rows, [], day, market with
        {
            CorporateDividendsByTicker = new Dictionary<string, List<HistoricalDividendEvent>>
            { { "TEST3", events.Select(e => e with { PaymentDate = null }).ToList() } }
        }, int.MaxValue).IncomeBook!;
        Assert.Equal((500, 522, 522), (open.Unresolved!.Count, open.RightsTotal, open.Rights.Count));
    }

    [Fact]
    public void LeapWindowAndSplit()
    {
        var result = Build([Ev()], Tx("split", "2024-01-14", "Desdobramento") with { EventFactor = 2 },
            Tx("edge", "2023-04-30", "Dividendo", 100), Tx("in", "2023-05-01", "Dividendo", 20));
        Assert.Equal(20, result.IncomeBook!.Rights.Single().Quantity);
        Assert.Equal(57, result.Total12mBrl);
        Assert.Equal(157, result.TotalAllTimeBrl);
    }

    // The identifier of an event changed with its source. What was saved by hand points to the previous one.
    [Theory]
    [InlineData("old")]
    [InlineData("old#1")]
    [InlineData("abc")]
    public void AnAdjustmentSavedWithThePreviousIdentifierStillApplies(string key)
    {
        var ev = Ev() with { Aliases = TextSet.Of("old") };
        DividendsConsolidatedSummary With(params HistoricalDividendEvent[] events) => PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(
            [Tx("buy", "2024-01-01", "Compra")], [], new(2024, 4, 30),
            new(CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { { "TEST3", [.. events] } },
                IncomeOverrides: [new("o", "u", key, "TEST3", "dividend", "override", "2024-02-28", null, 5, null, null, null, null, "")]));
        Assert.Equal(("o", 5d), (Assert.Single(With(ev).IncomeBook!.Rights).OverrideId, Assert.Single(With(ev).IncomeBook!.Rights).UnitNative));
        // Two installments that shared the identifier: without a number it was always the first.
        var both = With(ev, ev with { Installment = "2", PaymentDate = Ex.AddDays(20) }).IncomeBook!.Rights;
        Assert.Equal("1", Assert.Single(both, r => r.OverrideId == "o").Installment);
        // One payment of B3 that became the second installment here.
        if (key != "abc")
            Assert.Equal("2", Assert.Single(With(Ev(), Ev("2") with { PaymentDate = Ex.AddDays(20), Aliases = TextSet.Of("old") }).IncomeBook!.Rights,
                r => r.OverrideId == "o").Installment);
    }

    [Fact]
    public void AReceiptLinkedToThePreviousIdentifierStaysLinked()
    {
        var right = Assert.Single(Build([Ev() with { Aliases = TextSet.Of("old") }], Tx("m", "2024-03-04", "Dividendo", 17, "old#1")).IncomeBook!.Rights);
        Assert.Equal(("linked", "m"), (right.Status, right.TransactionId));
    }
}
