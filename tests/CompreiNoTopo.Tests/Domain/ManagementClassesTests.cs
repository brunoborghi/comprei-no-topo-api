using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;
using Row = CompreiNoTopo.Domain.Services.ManagementRow;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementClassesTests
{
    private static readonly Dictionary<string, string> Classes = new() { ["A"] = "Ações BR", ["B"] = "Ações BR", ["C"] = "FIIs" };

    private static Row Held(string month, decimal start, decimal balance, decimal flow = 0, decimal? weighted = null,
        decimal income = 0, params string[] labels) => new(month, start, balance, flow, weighted ?? flow, income, 0, false, labels, null);

    private static ManagementClass One(Dictionary<string, List<Row>> months, string key = "Ações BR") =>
        ManagementClasses.Build(months, Classes).Single(c => c.Key == key);

    [Fact]
    public void MembersAreSummedBeforeTheRateAndClassesStayApart()
    {
        var months = new Dictionary<string, List<Row>>
        {
            ["A"] = [Held("2025-01", 0, 110, 100), Held("2025-02", 110, 120, income: 1)],
            ["B"] = [Held("2025-01", 0, 100, 100), Held("2025-02", 100, 110, 0, 0, 0, "prior_close")],
            ["C"] = [Held("2025-02", 0, 50, 50)]
        };
        var stocks = One(months);
        // 210 / 200, then (230 + 1) / 210
        Assert.Equal(15.5m, decimal.Round(stocks.LinkedPct!.Value, 10));
        Assert.Equal(("estimated", "2025-01", 2, 0), (stocks.LinkedQuality, stocks.From, stocks.Months, stocks.BlockedMonths));
        Assert.Equal(1, stocks.Estimates["prior_close"]);
        Assert.Equal((0m, "verified", 1), (One(months, "FIIs").LinkedPct, One(months, "FIIs").LinkedQuality, One(months, "FIIs").Months));
    }

    [Fact]
    public void ConversionInsideTheClassIsNotAFlow()
    {
        var stocks = One(new()
        {
            ["A"] = [Held("2025-01", 0, 100, 100), Held("2025-02", 100, 0, -110, -55)],
            ["B"] = [Held("2025-02", 0, 110, 110, 55)]
        });
        Assert.Equal(10m, decimal.Round(stocks.LinkedPct!.Value, 10));
        Assert.Equal("verified", stocks.LinkedQuality);
    }

    [Fact]
    public void BlockedMemberSkipsTheMonthAndTheChainResumes()
    {
        var stocks = One(new()
        {
            ["A"] = [Held("2025-01", 0, 100, 100), Held("2025-02", 100, 110), Held("2025-03", 110, 121), Held("2025-04", 121, 133.1m)],
            ["B"] =
            [
                Held("2025-01", 0, 50, 50), new("2025-02", 50, null, 0, 0, 0, 0, false, [], "missing_close"),
                new("2025-03", null, 50, 0, 0, 0, 0, false, [], "missing_opening"), Held("2025-04", 50, 55)
            ]
        });
        Assert.Equal(10m, decimal.Round(stocks.LinkedPct!.Value, 10));
        Assert.Equal(("partial", 2, 2, "missing_close", "2025-02"),
            (stocks.LinkedQuality, stocks.Months, stocks.BlockedMonths, stocks.Blocker, stocks.BlockerMonth));

        var none = One(new() { ["A"] = [new("2025-01", 0, null, 100, 100, 0, 0, false, [], "missing_close")] });
        Assert.Equal((null, "unavailable", 0, 1), (none.LinkedPct, none.LinkedQuality, none.Months, none.BlockedMonths));
    }

    [Fact]
    public void ClassOfDailyContractsAveragesTheirRatesAndIdleMonthsAreLeftOut()
    {
        Row Daily(decimal start, decimal rate) => new("2025-02", start, start, 0, 0, 0, rate, true, ["daily_curve"], null);
        var stocks = One(new()
        {
            ["A"] = [Daily(100, 1), new("2025-03", 0, 0, 0, 0, 0, 0, false, [], null, true)],
            ["B"] = [Daily(300, 3)]
        });
        Assert.Equal((2.5m, 1, "estimated"), (stocks.LinkedPct, stocks.Months, stocks.LinkedQuality));

        // One member on the monthly method puts the whole class on summed balances.
        var mixed = One(new() { ["A"] = [Daily(100, 1)], ["B"] = [Held("2025-02", 300, 330)] });
        Assert.Equal(7.5m, mixed.LinkedPct);
    }

    [Fact]
    public void ClosedPositionCountsInTheMonthsItExisted()
    {
        PortfolioTransaction Tx(string id, string date, string type, string ticker, double qty, double price) =>
            new(id, "u", date, "Negociação", type, ticker, "Ações BR", qty, price, qty * price, 0, "Confirmado", "");
        var end = new DateOnly(2025, 3, 31);
        var market = new ConsolidationMarketContext(AsOfDate: end,
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = new Dictionary<string, double> { ["2025-01"] = 11 },
                ["XYZ3"] = new Dictionary<string, double> { ["2025-02"] = 10, ["2025-03"] = 11 }
            },
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ABC3"] = [], ["XYZ3"] = [] },
            RawCloseBasis: true);
        PortfolioTransaction[] rows = [Tx("1", "2025-01-01", "Compra", "ABC3", 10, 10), Tx("2", "2025-02-10", "Venda", "ABC3", 10, 12),
            Tx("3", "2025-02-10", "Compra", "XYZ3", 12, 10)];
        PortfolioAsset held = new("XYZ3", "u", "XYZ3", "XYZ3", "Ações BR", "Outros", "BRL", 12, 10, 11, 1, 132, 120);
        var scope = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [held], end, market)
            .Returns!.ManagementScope!;
        var stocks = scope.Classes.Single();
        // The purchase weighs from the start of its day and the sale to the end of it, so the
        // swap of the 10th leaves one day of the 28 on the base of February.
        var february = 1 + 10m / (110m + 120m / 28m);
        Assert.Equal(decimal.Round((1.1m * february * 1.1m - 1) * 100m, 8), decimal.Round(stocks.LinkedPct!.Value, 8));
        Assert.Equal(("Ações BR", "2025-01", 3, 0), (stocks.Key, stocks.From, stocks.Months, stocks.BlockedMonths));
        Assert.Equal("XYZ3", scope.Instruments.Single().Key);
    }
}
