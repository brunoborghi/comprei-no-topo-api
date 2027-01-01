using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

/// The income book is complete when every asset held has its income confirmed, and says which ones do not and why.
public sealed class IncomeCoverageTests
{
    private static readonly DateOnly Day = new(2024, 4, 30);

    private static PortfolioTransaction Tx(string ticker, string assetClass = "Ações BR", string type = "Compra", string date = "2023-01-02",
        double amount = 20, string status = "Confirmado") =>
        new(ticker + type + date, "u", date, "Negociação", type, ticker, assetClass, 10, 2, amount, 0, status, "");

    private static HistoricalDividendEvent Paid(DateOnly ex, DateOnly? record, string source = "brapi") =>
        new(ex, 1, "BRL", PaymentDate: ex.AddDays(10), Source: source, EventId: $"e{ex:yyyyMMdd}", RecordDate: record);

    private static ConsolidationMarketContext Market(Dictionary<string, List<HistoricalDividendEvent>> events, Dictionary<string, string?>? gaps = null) =>
        new(AsOfDate: Day, CorporateDividendsByTicker: events, IncomeGaps: gaps);

    private static IncomeBook Build(ConsolidationMarketContext? market, params PortfolioTransaction[] rows) =>
        PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [], Day, market).DividendsSummary!.IncomeBook!;

    private static string[] Told(IncomeBook book)
    {
        Assert.Equal(book.Complete, book.Gaps!.Count == 0);
        return [.. book.Gaps.Select(g => $"{g.Ticker} {g.AssetClass}: {string.Join(", ", g.Reasons)}")];
    }

    [Fact]
    public void AnAssetThatPaysNothingIsNotAGapAndOneNobodyAnsweredAboutIs()
    {
        var ex = new DateOnly(2024, 3, 1);
        var events = new Dictionary<string, List<HistoricalDividendEvent>> { ["AAAA3"] = [Paid(ex, ex)] };
        PortfolioTransaction[] rows = [Tx("AAAA3"), Tx("BBBB3"), Tx("CCCC34", "BDRs")];
        Assert.Empty(Told(Build(Market(events, new() { ["AAAA3"] = null, ["BBBB3"] = null, ["CCCC34"] = null }), rows)));
        Assert.Equal(["BBBB3 Ações BR: source_unavailable", "CCCC34 BDRs: not_covered"],
            Told(Build(Market(events, new() { ["AAAA3"] = null, ["BBBB3"] = "source_unavailable", ["CCCC34"] = "not_covered" }), rows)));
        // Without the state of the sources, the absence of events says nothing.
        Assert.Equal(["BBBB3 Ações BR: source_unavailable", "CCCC34 BDRs: source_unavailable"], Told(Build(Market(events), rows)));
    }

    [Fact]
    public void OnlyWhatWasHeldAndCanPayCounts()
    {
        var market = Market([], new() { ["AAAA3"] = "source_unavailable" });
        Assert.Empty(Told(Build(market, Tx("AAAA3", status: "Cancelado"))));
        Assert.Empty(Told(Build(market, Tx("AAAA3"), Tx("AAAA3", type: "Venda"))));
        // A receipt without the purchase shows that it was held.
        Assert.Single(Told(Build(market, Tx("AAAA3", type: "Dividendo"))));
        // Sold long ago, but there was a right to confirm while it was held.
        Assert.Single(Told(Build(market, Tx("AAAA3"), Tx("AAAA3", type: "Venda", date: "2023-06-01"))));
        Assert.Empty(Told(Build(null, Tx("BTC", "Cripto"), Tx("CDB-TESTE", "Renda Fixa"))));
    }

    [Fact]
    public void AMissingRecordDateIsAGapOnlyWhenTheQuantityChangedAroundIt()
    {
        var ex = new DateOnly(2024, 3, 1);
        string[] With(params PortfolioTransaction[] rows) =>
            Told(Build(Market(new() { ["AAAA3"] = [Paid(ex, null), Paid(new(2022, 3, 1), null)] }, new() { ["AAAA3"] = null }), rows));
        Assert.Empty(With(Tx("AAAA3")));
        Assert.Equal(["AAAA3 Ações BR: missing_record_date"], With(Tx("AAAA3"), Tx("AAAA3", date: "2024-02-29")));
        Assert.Equal(["AAAA3 Ações BR: missing_record_date"], With(Tx("AAAA3"), Tx("AAAA3", type: "Venda", date: "2024-03-04")));
        Assert.Empty(With(Tx("AAAA3"), Tx("AAAA3", type: "Venda", date: "2024-03-20")));
    }

    [Fact]
    public void ACancelledReceiptIsNotAGapAndAnInvalidOneIs()
    {
        var market = Market([], new() { ["AAAA3"] = null });
        Assert.Empty(Told(Build(market, Tx("AAAA3"), Tx("AAAA3", type: "Dividendo", date: "2024-01-10", status: "Cancelado"))));
        Assert.Equal(["AAAA3 Ações BR: invalid_receipt"],
            Told(Build(market, Tx("AAAA3"), Tx("AAAA3", type: "Dividendo", date: "2024-01-10", amount: -1))));
    }

    [Fact]
    public void ARightStillOpenTellsItsReason()
    {
        var ex = new DateOnly(2024, 3, 1);
        var market = Market(new() { ["AAAA3"] = [Paid(ex, ex) with { PaymentDate = null }], ["TEST11"] = [Paid(ex, ex) with { Currency = "USD" }] },
            new() { ["AAAA3"] = null, ["TEST11"] = null });
        Assert.Equal(["AAAA3 Ações BR: missing_payment", $"TEST11 {PortfolioConstants.ListedFunds}: missing_fx"],
            Told(Build(market, Tx("AAAA3"), Tx("TEST11", PortfolioConstants.ListedFunds))));
    }

    [Fact]
    public void ALongHistoryIsCompleteAndSaysThatTheListWasCut()
    {
        List<HistoricalDividendEvent> Days(DateOnly first) => [.. Enumerable.Range(0, 520).Select(i => Paid(first.AddDays(i), first.AddDays(i)))];
        var book = Build(Market(new() { ["AAAA3"] = Days(new(2022, 11, 1)) }, new() { ["AAAA3"] = null }), Tx("AAAA3", date: "2022-10-03"));
        Assert.Empty(Told(book));
        Assert.Equal((500, 520), (book.Rights.Count, book.RightsTotal));
        // The cut is before the last twelve months: what this reader sums is whole.
        Assert.True(FireReference.ReadIncome(book)!.Complete);
        // Two rights a day: now it is inside them.
        var twice = Days(new(2023, 6, 1)).Take(300).SelectMany(e => new[] { e, e with { EventId = e.EventId + "b", IsJcp = true } }).ToList();
        var dense = Build(Market(new() { ["AAAA3"] = twice }, new() { ["AAAA3"] = null }), Tx("AAAA3", date: "2022-10-03"));
        Assert.True(dense.Complete);
        Assert.False(FireReference.ReadIncome(dense)!.Complete);
    }
}
