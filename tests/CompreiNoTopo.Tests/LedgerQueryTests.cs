using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

public class LedgerQueryTests
{
    static readonly DateOnly Today = new(2025, 2, 28);
    static PortfolioSnapshot Data(int count, string uid = "a", long revision = 1, int assets = 1) =>
        new(uid, [], Enumerable.Range(0, count).Select(i => new PortfolioTransaction(i.ToString("D5"), uid,
            "2025-01-02", "Renda", "Dividendo", "ABC" + (i % assets), "Ações BR", 1, 1.23, 1.23, 0, "Pago", "")).ToList(),
            [], [], [], new(), "", Coverage: new(revision, revision, count, 0, 0, true, "current"));

    [Theory]
    [InlineData(499, 60)]
    [InlineData(500, 61)]
    [InlineData(501, 61)]
    [InlineData(2000, 61)]
    [InlineData(20000, 61)]
    public void Boundaries(int count, int assets)
    {
        var data = Data(count, assets: assets);
        var filter = new LedgerFilter("income", To: "2025-02-28");
        var market = new ConsolidationMarketContext(CorporateDividendsByTicker:
            data.Transactions.Select(t => t.Ticker!).Distinct().ToDictionary(k => k, _ => new List<HistoricalDividendEvent>()));
        var legacy = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(data.Transactions, [], Today, market);
        Assert.Equal(Math.Min(count, 500), legacy.Entries.Count);
        var first = LedgerQuery.Build(data, "a", Today, filter, market);
        Assert.Equal(count, first.TotalCount);
        Assert.Equal(count - 50, first.Omitted);
        Assert.Equal(1.23m * count, first.KnownAmountBrl);
        Assert.Equal(0m, first.Months.Last().AmountBrl);
        var export = LedgerQuery.Build(data, "a", Today, filter, market, exportQuery: first.QueryId);
        Assert.Equal(assets, export.Rows.Select(r => r.Instrument).Distinct().Count());
        Assert.Equal(first.KnownAmountBrl, export.Rows.Sum(r => r.AmountBrl));
        Assert.Equal(first.KnownAmountBrl, first.Months.Sum(m => m.AmountBrl));
        if (count != 501) return;
        List<LedgerRow> rows = [];
        for (LedgerPage? page = first; page != null; page = page.NextCursor is { } c ? LedgerQuery.Build(data, "a", Today, filter, market, c) : null)
            rows.AddRange(page.Rows);
        Assert.Equal(export.Rows, rows.ToArray());
        Assert.Equal(616.23m, rows.Sum(r => r.AmountBrl));
        Assert.Equal("00500", rows.Last().Id);
    }

    [Fact]
    public void SoleOlderMatchAndUnknownMonth()
    {
        var data = Data(501);
        data.Transactions[500] = data.Transactions[500] with { Date = "2024-12-31" };
        var filter = new LedgerFilter(Q: "00500", To: "2025-02-28");
        var only = LedgerQuery.Build(data, "a", Today, filter);
        Assert.Equal("2024-12", only.Months.First().Month);
        Assert.Equal(1.23m, Assert.Single(LedgerQuery.Build(data, "a", Today, filter, exportQuery: only.QueryId).Rows).AmountBrl);
        var gap = LedgerQuery.Build(data, "a", Today, filter with { View = "income" });
        Assert.Null(gap.TotalCount);
        Assert.Null(gap.Months.Last().AmountBrl);
        Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, "a", Today, filter with { View = "income" }, exportQuery: gap.QueryId));
    }

    [Fact]
    public void LinkedRightAndManualPaymentAreNotAddedTogether()
    {
        var data = Data(2);
        data.Transactions[0] = data.Transactions[0] with { Date = "2024-12-01", Type = "Compra", Quantity = 10 };
        data.Transactions[1] = data.Transactions[1] with { ExternalId = "abc#1", TotalBrl = 17 };
        var market = new ConsolidationMarketContext(CorporateDividendsByTicker:
            new Dictionary<string, List<HistoricalDividendEvent>>
            {
                ["ABC0"] = [new(new(2024,12,20),2,"BRL",PaymentDate:new(2025,1,2),EventId:"abc",
                    WithholdingNative:3,RecordDate:new(2024,12,20))]
            });
        var paid = LedgerQuery.Build(data, "a", Today, new("income", From: "2025-01-01", Status: "Pago",
            AssetClass: "Ações BR", Source: "manual", Instrument: "abc0"), market);
        Assert.Equal(17m, Assert.Single(paid.Rows).AmountBrl);
        var right = LedgerQuery.Build(data, "a", Today, new("rights", To: "2024-12-31"), market);
        Assert.Equal("linked", Assert.Single(right.Rows).Status);
        Assert.Equal(17m, right.KnownAmountBrl);
        Assert.False(new LedgerFilter(From: "2025-02-29").Valid);
        Assert.False(new LedgerFilter(Size: 201).Valid);
    }

    [Fact]
    public void SerializedExample()
    {
        var data = Data(2);
        var result = LedgerQuery.Build(data, "a", Today, new(Size: 1));
        var json = System.Text.Json.JsonSerializer.Serialize(result, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Contains("\"nextCursor\"", json);
        Assert.DoesNotContain("ownerId", json);
        Assert.DoesNotContain("readToken", json);
        if (Environment.GetEnvironmentVariable("LEDGER_EXAMPLE") is { } path) File.WriteAllText(path, json);
    }

    [Fact]
    public void Restart()
    {
        var filter = new LedgerFilter();
        var page = LedgerQuery.Build(Data(501), "a", Today, filter);
        foreach (var (uid, rev, q) in new[] { ("b", 1, filter), ("a", 2, filter), ("a", 1, filter with { Q = "ABC" }) })
        {
            var data = Data(501, uid, rev);
            Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, uid, Today, q, cursor: page.NextCursor));
            Assert.Throws<LedgerRestartException>(() => LedgerQuery.Build(data, uid, Today, q, exportQuery: page.QueryId));
        }
    }
}
