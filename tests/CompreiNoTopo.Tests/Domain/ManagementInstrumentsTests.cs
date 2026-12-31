using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ManagementInstrumentsTests
{
    private static readonly DateOnly March = new(2025, 3, 31);

    private static PortfolioTransaction Tx(string id, string date, string type, double qty, double price) =>
        new(id, "u", date, "Negociação", type, "ABC3", "Ações BR", qty, price, qty * price, 0, "Confirmado", "");

    private static PortfolioAsset Held(double qty, double balance, double invested, string ticker = "ABC3") =>
        new(ticker, "u", ticker, ticker, "Ações BR", "Outros", "BRL", qty, invested / qty, balance / qty, 1, balance, invested);

    private static ConsolidationMarketContext Market(DateOnly end, Dictionary<string, double> prices, bool raw = true,
        bool incomeUnavailable = false) => new(AsOfDate: end,
        MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>> { ["ABC3"] = prices },
        CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["ABC3"] = [] },
        IncomeUnavailable: incomeUnavailable ? new HashSet<string> { "ABC3" } : null, RawCloseBasis: raw);

    private static ReturnReport Build(PortfolioTransaction[] rows, PortfolioAsset[] assets, DateOnly end,
        ConsolidationMarketContext market) =>
        PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, assets, end, market).Returns!;

    private static Dictionary<string, double> Prices(params double[] closes) =>
        closes.Select((close, i) => (Month: $"2025-{i + 1:D2}", close)).Where(x => x.close > 0)
            .ToDictionary(x => x.Month, x => x.close);

    private static ManagementInstrument One(ReturnReport report) => report.ManagementScope!.Instruments.Single();

    [Fact]
    public void VerifiedSeriesMatchesTheObservedCumulativeRate()
    {
        var report = Build([Tx("b", "2025-01-01", "Compra", 10, 10)], [Held(10, 90, 100)], March,
            Market(March, Prices(11, 12, 9)));
        var item = One(report);
        Assert.Equal("ABC3", item.Key);
        Assert.Equal(report.Instruments.Single().Points[^1].LinkedPct, item.LinkedPct);
        Assert.Equal(-10m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal("verified", item.LinkedQuality);
        Assert.Empty(item.Estimates);
        Assert.Equal(("2025-01", 3), (item.From, item.Months));
        Assert.Null(item.Blocker);
    }

    [Fact]
    public void AnnouncedIncomeWithoutPaymentDateEntersOnlyTheManagementView()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10)];
        var market = Market(March, Prices(11, 12, 9)) with
        {
            CorporateDividendsByTicker = new Dictionary<string, List<HistoricalDividendEvent>>
            {
                ["ABC3"] = [new(new(2025, 2, 10), 0.4, "BRL", false, null, "yahoo", "Dividendo")]
            }
        };
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, rows, [Held(10, 90, 100)], March, market);
        var item = One(summary.Returns!);
        // 1.10 * (124 / 110) * 0.75 - 1
        Assert.Equal(-7m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal("estimated", item.LinkedQuality);
        Assert.Equal(1, item.Estimates["ex_date_income"]);

        // The official book still has no payment, and the strict series counts no income.
        Assert.Equal(0, summary.DividendsSummary!.TotalAllTimeBrl);
        Assert.Empty(summary.DividendsSummary!.Entries);
        Assert.Equal("missing_payment", summary.DividendsSummary!.IncomeBook!.Rights.Single().Status);
        Assert.All(summary.Returns!.Instruments.Single().Points, p => Assert.True(p.Input.Income is null or 0m));
    }

    private static readonly YieldCurveConfig Fixed = new("prefixado", 12);

    private static PortfolioTransaction Money(string id, string date, string type, double amount, string cls = "Renda Fixa",
        YieldCurveConfig? curve = null) =>
        new(id, "u", date, "Negociação", type, "RDB-TEST", cls, amount, 1, amount, 0, "Confirmado", "", YieldCurve: curve);

    private static double Grown(string from, DateOnly to) =>
        FixedIncomeYieldEngine.ComputeDetailedAccrual([Money("x", from, "Aporte", 1000, curve: Fixed)], Fixed, to).TwrQuota;

    private static PortfolioAsset Contract(double balance, double invested, string cls = "Renda Fixa", YieldCurveConfig? curve = null) =>
        Held(1, balance, invested, "RDB-TEST") with { AssetClass = cls, YieldCurve = curve };

    [Fact]
    public void CurveKeptOnlyOnTheAssetRecordValuesEveryMonth()
    {
        const string cls = "Previdência / Outros";
        PortfolioTransaction[] rows = [Money("1", "2025-01-02", "Aporte", 1000, cls), Money("2", "2025-02-03", "Aporte", 1000, cls),
            Money("3", "2025-03-03", "Aporte", 1000, cls)];
        var report = Build(rows, [Contract(3050, 3000, cls, Fixed)], March, new ConsolidationMarketContext(AsOfDate: March));
        var item = One(report);
        // The return of the contract over the whole period, whatever was added along the way.
        Assert.Equal((Grown("2025-01-02", March) - 1) * 100, (double)item.LinkedPct!.Value, 6);
        Assert.Equal(("2025-01", 3), (item.From, item.Months));
        Assert.Equal(3, item.Estimates["daily_curve"]);
        Assert.All(report.Instruments.Single().Points, p => Assert.Equal(("contract_curve", "asset_curve", null),
            (p.Input.Source, p.Input.Estimate, p.Input.Gap)));
    }

    [Fact]
    public void ContractAccruesOnlyOnTheDaysTheMoneyWasApplied()
    {
        var out5 = new DateOnly(2025, 2, 5);
        var redeemed = Math.Round(1000 * Grown("2025-01-02", out5), 2);
        PortfolioTransaction[] rows = [Money("1", "2025-01-02", "Aporte", 1000, curve: Fixed),
            Money("2", "2025-02-05", "Retirada", redeemed, curve: Fixed), Money("3", "2025-02-25", "Aporte", 1000, curve: Fixed)];
        var report = Build(rows, [Contract(1010, 1000)], March, new ConsolidationMarketContext(AsOfDate: March));
        var item = One(report);
        var applied = Grown("2025-01-02", out5) * Grown("2025-02-25", March);
        Assert.Equal((applied - 1) * 100, (double)item.LinkedPct!.Value, 4);
        Assert.True((double)item.LinkedPct.Value < (Grown("2025-01-02", March) - 1) * 100 - 0.3);
        Assert.Null(item.Blocker);
    }

    [Fact]
    public void ContractHeldWithoutMovementKeepsTheMonthlyResult()
    {
        var report = Build([Money("1", "2025-01-02", "Aporte", 1000, curve: Fixed)], [Contract(1010, 1000)], March,
            new ConsolidationMarketContext(AsOfDate: March));
        var item = One(report);
        var strict = report.Instruments.Single().Points[^1].LinkedPct!.Value;
        Assert.InRange(item.LinkedPct!.Value - strict, -0.05m, 0.05m);
    }

    [Fact]
    public void UncoveredIncomeUsesKnownPaymentsWithoutChangingTheObservedSeries()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10), Tx("d", "2025-02-10", "Dividendo", 1, 4)];
        var report = Build(rows, [Held(10, 90, 100)], March, Market(March, Prices(11, 12, 9), incomeUnavailable: true));
        var item = One(report);
        // 1.10 * (124 / 110) * 0.75 - 1
        Assert.Equal(-7m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal("estimated", item.LinkedQuality);
        Assert.True(item.Estimates["known_payments_only"] >= 1);
        var strict = report.Instruments.Single().Points[^1];
        Assert.Null(strict.LinkedPct);
        Assert.Equal("income_coverage", strict.Gap);
    }

    [Fact]
    public void MissingCloseInTheMiddleDoesNotBlock()
    {
        var report = Build([Tx("b", "2025-01-01", "Compra", 10, 10)], [Held(10, 90, 100)], March,
            Market(March, Prices(11, 0, 9)));
        var item = One(report);
        Assert.Null(item.Blocker);
        Assert.Equal(-10m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal("estimated", item.LinkedQuality);
        Assert.True(item.Estimates.ContainsKey("prior_close") || item.Estimates.ContainsKey("ledger_cost"));
    }

    [Fact]
    public void QuantityEventMarksEveryMarketCloseAtCostAndAnchorsOnThePosition()
    {
        PortfolioTransaction[] rows =
        [
            Tx("b", "2025-01-01", "Compra", 10, 10),
            Tx("s", "2025-02-02", "Desdobramento", 0, 0) with { EventFactor = 2 }
        ];
        var market = Market(March, Prices(5, 5, 5), raw: false) with
        {
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>>
            {
                ["ABC3"] = [new(new DateOnly(2025, 2, 2), 2)]
            }
        };
        var report = Build(rows, [Held(20, 130, 100)], March, market);
        // The observed close before the event multiplies old units by an adjusted price.
        Assert.Equal(50m, report.Instruments.Single().Points[0].Input.Balance);
        var item = One(report);
        Assert.Equal(30m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal(2, item.Estimates["split_cost"]);
        Assert.Equal(1, item.Estimates["position_mark"]);
        Assert.Equal("estimated", item.LinkedQuality);
    }

    [Fact]
    public void ReopenedPositionKeepsTheChainAndSkipsIdleMonths()
    {
        var end = new DateOnly(2025, 6, 30);
        PortfolioTransaction[] rows =
        [
            Tx("b1", "2025-01-01", "Compra", 10, 10), Tx("v", "2025-02-10", "Venda", 10, 12),
            Tx("d", "2025-03-10", "Dividendo", 1, 4), Tx("b2", "2025-05-02", "Compra", 10, 10)
        ];
        var item = One(Build(rows, [Held(10, 120, 100)], end, Market(end, Prices(11, 12, 12, 12, 11, 12))));
        Assert.Null(item.Blocker);
        // 1.10 * (120 / 110) * 1.10 * (120 / 110) - 1. The sale is measured on the opening balance.
        Assert.Equal(44m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal(4, item.Months);
        Assert.Equal(1, item.Estimates["no_exposure"]);
    }

    [Fact]
    public void CollapseAfterALatePurchaseIsALossAndNotAnInvalidRate()
    {
        PortfolioTransaction[] rows = [Tx("b1", "2025-01-01", "Compra", 10, 10), Tx("b2", "2025-02-27", "Compra", 20, 10)];
        var item = One(Build(rows, [Held(30, 30, 300)], March, Market(March, Prices(11, 1, 1))));
        Assert.Null(item.Blocker);
        // 11 to 10 at the purchase, then 10 to 1.
        Assert.Equal(-90m, decimal.Round(item.LinkedPct!.Value, 10));
    }

    [Fact]
    public void LargePurchaseAfterARiseDoesNotDiluteTheMonth()
    {
        var end = new DateOnly(2025, 2, 28);
        PortfolioTransaction[] rows = [Tx("b1", "2025-01-01", "Compra", 10, 10), Tx("b2", "2025-02-26", "Compra", 40, 20)];
        var report = Build(rows, [Held(50, 1000, 900)], end, Market(end, Prices(10, 20)));
        // The position doubled before the purchase. Day weighting would report 53.8%.
        Assert.Equal(100m, decimal.Round(One(report).LinkedPct!.Value, 10));
        // A month without trades is unchanged, and the class still sums its members.
        Assert.InRange(report.ManagementScope!.Classes.Single().LinkedPct!.Value, 53m, 54m);
    }

    [Fact]
    public void ProfitOnAPositionOpenedAndClosedInTheSameMonthIsMeasuredOnTheAmountInvested()
    {
        var end = new DateOnly(2025, 2, 28);
        PortfolioTransaction[] rows =
        [
            Tx("b1", "2025-01-13", "Compra", 10, 10), Tx("v", "2025-01-19", "Venda", 10, 11),
            Tx("b2", "2025-02-01", "Compra", 10, 10)
        ];
        var item = One(Build(rows, [Held(10, 110, 100)], end, Market(end, Prices(10, 11))));
        Assert.Equal(21m, decimal.Round(item.LinkedPct!.Value, 10));
    }

    [Fact]
    public void MonthsMarkedAtCostTakeTheChangeBetweenTrades()
    {
        PortfolioTransaction[] rows =
        [
            Tx("b", "2025-01-01", "Compra", 10, 10),
            Tx("s", "2025-01-15", "Desdobramento", 0, 0) with { EventFactor = 2 },
            Tx("b2", "2025-02-10", "Compra", 20, 15)
        ];
        var market = Market(March, Prices(5, 5, 5), raw: false) with
        {
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>>
            {
                ["ABC3"] = [new(new DateOnly(2025, 1, 15), 2)]
            }
        };
        var item = One(Build(rows, [Held(40, 720, 400)], March, market));
        // 20 units worth 100 are worth 300 at the second purchase; 600 then end at 720.
        Assert.Equal(260m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.True(item.Estimates.ContainsKey("split_cost"));
    }

    private static PortfolioTransaction Us(string id, string ticker, string date, string type, double qty, double price) =>
        new(id, "u", date, "Negociação", type, ticker, "Ações BR", qty, price, qty * price, 0, "Confirmado", "");

    [Fact]
    public void SuccessorCarriesTheHistoryOfTheCatalogedPredecessor()
    {
        var end = new DateOnly(2025, 3, 31);
        PortfolioTransaction[] rows =
        [
            Us("a", "IRCP", "2025-01-02", "Compra", 10, 10), Us("b", "IRCP", "2025-02-10", "Venda", 10, 12),
            Us("c", "IRS", "2025-02-10", "Compra", 6, 20)
        ];
        var market = new ConsolidationMarketContext(AsOfDate: end,
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["IRCP"] = new Dictionary<string, double> { ["2025-01"] = 11 },
                ["IRS"] = new Dictionary<string, double> { ["2025-02"] = 20, ["2025-03"] = 25 }
            },
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { ["IRCP"] = [], ["IRS"] = [] },
            RawCloseBasis: true);
        var item = One(Build(rows, [Held(6, 150, 120, "IRS")], end, market));
        // 10 to 12 under the old code, then 20 to 25 under the new one.
        Assert.Equal(50m, decimal.Round(item.LinkedPct!.Value, 10));
        Assert.Equal(("2025-01", 3, 1), (item.From, item.Months, item.Estimates["predecessor"]));

        // The same two trades under codes outside the catalog stay apart.
        var apart = One(Build(rows.Select(t => t with { Ticker = t.Ticker == "IRCP" ? "OLD3" : "NEW3" }).ToArray(),
            [Held(6, 150, 120, "NEW3")], end, market with
            {
                MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>
                {
                    ["OLD3"] = new Dictionary<string, double> { ["2025-01"] = 11 },
                    ["NEW3"] = new Dictionary<string, double> { ["2025-02"] = 20, ["2025-03"] = 25 }
                },
                CorporateDividendsByTicker = new Dictionary<string, List<HistoricalDividendEvent>> { ["OLD3"] = [], ["NEW3"] = [] }
            }));
        Assert.Equal(25m, decimal.Round(apart.LinkedPct!.Value, 10));
        Assert.False(apart.Estimates.ContainsKey("predecessor"));
    }

    [Fact]
    public void LossOnAPositionOpenedAndClosedInTheSameMonthIsNotATotalLoss()
    {
        var end = new DateOnly(2025, 2, 28);
        PortfolioTransaction[] rows =
        [
            Tx("b1", "2025-01-13", "Compra", 10, 10), Tx("v", "2025-01-19", "Venda", 10, 9.9),
            Tx("b2", "2025-02-01", "Compra", 10, 10)
        ];
        var report = Build(rows, [Held(10, 110, 100)], end, Market(end, Prices(10, 11)));
        var item = One(report);
        Assert.Null(item.Blocker);
        // A loss of 1 on 100 held for a week, then 10% in February. Never the net flow as the base.
        Assert.InRange(item.LinkedPct!.Value, 4m, 9.5m);
        var group = report.ManagementScope!.Classes.Single();
        Assert.Equal((0, null), (group.BlockedMonths, group.Blocker));
        Assert.InRange(group.LinkedPct!.Value, 4m, 9.5m);
    }

    [Fact]
    public void OrphanPositionIsListedWithItsReason()
    {
        var report = Build([Tx("b", "2025-01-01", "Compra", 10, 10)], [Held(10, 90, 100), Held(5, 50, 50, "XYZ3")],
            March, Market(March, Prices(11, 12, 9)));
        var items = report.ManagementScope!.Instruments;
        Assert.Equal(new[] { "ABC3", "XYZ3" }, items.Select(x => x.Key));
        Assert.Equal((null, "unavailable", "unsupported_book", 0),
            (items[1].LinkedPct, items[1].LinkedQuality, items[1].Blocker, items[1].Months));
        Assert.NotNull(items[0].LinkedPct);
    }

    [Fact]
    public void ClosedPositionsAreNotListed()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10), Tx("v", "2025-02-10", "Venda", 10, 12)];
        var report = Build(rows, [], March, Market(March, Prices(11, 12, 9)));
        Assert.Empty(report.ManagementScope!.Instruments);
    }

    [Fact]
    public void OpeningMonthIsMeasuredOnTheAmountInvested()
    {
        var end = new DateOnly(2025, 1, 31);
        var report = Build([Tx("b", "2025-01-31", "Compra", 10, 10.2)], [Held(10, 100, 102)], end,
            Market(end, Prices(10)));
        Assert.True(report.Instruments.Single().Points[0].ReturnPct < -50m);
        Assert.InRange(One(report).LinkedPct!.Value, -2.1m, -1.9m);
    }

    [Fact]
    public void InstrumentsSurvivePersistenceAndKeepTheRevisionStable()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10), Tx("d", "2025-02-10", "Dividendo", 1, 4)];
        ReturnReport Run() => Build(rows, [Held(10, 90, 100)], March, Market(March, Prices(11, 12, 9), incomeUnavailable: true));
        var report = Run();
        var restored = FirestorePortfolioRepository.UnpackReturns(FirestorePortfolioRepository.PackReturns(report));
        Assert.Equal(JsonSerializer.Serialize(report.ManagementScope), JsonSerializer.Serialize(restored!.ManagementScope));
        Assert.Single(restored.ManagementScope!.Instruments);
        Assert.Equal(3, restored.ManagementScope.Instruments[0].EstimatedMonths.Count);
        Assert.Equal(report.Revision, Run().Revision);
    }

    [Fact]
    public void MonthsWithoutConfirmedIncomePublishTheirEstimatedRate()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10), Tx("d", "2025-02-10", "Dividendo", 1, 4)];
        var report = Build(rows, [Held(10, 90, 100)], March, Market(March, Prices(11, 12, 9), incomeUnavailable: true));
        var item = One(report);
        Assert.Equal(["2025-01", "2025-02", "2025-03"], item.EstimatedMonths.Select(m => m.Month));
        Assert.Equal([10m, 12.7272727273m, -25m], item.EstimatedMonths.Select(m => decimal.Round(m.ReturnPct, 10)));
        Assert.All(item.EstimatedMonths, m => Assert.Equal(("estimated", "income_coverage"), (m.Quality, m.Reason)));
        Assert.All(item.EstimatedMonths, m => Assert.Equal(["known_payments_only"], m.Estimates));
        var chained = item.EstimatedMonths.Aggregate(1m, (total, m) => total * (1 + m.ReturnPct / 100m));
        Assert.Equal(item.LinkedPct!.Value, (chained - 1) * 100m, 10);

        // The observed series, the class and the portfolio still have no rate. The risk of the instrument says its months are estimated.
        Assert.All(new[] { report.Instruments.Single(), report.Classes.Single(), report.Portfolio }.SelectMany(s => s.Points),
            p => Assert.Equal((null, "income_coverage"), (p.ReturnPct, p.Gap)));
        var risk = PortfolioRisk.Build(report, [])!;
        Assert.Equal(new RiskMetric(null, 3, "insufficient_overlap", "estimated_months") { EstimatedN = 3 }, risk.Rows.Single(r => r.Scope == "instrument").Volatility);
        Assert.Equal(0, risk.Rows.Single(r => r.Scope == "class").Volatility.N);
        var json = JsonSerializer.SerializeToElement(item, JsonSerializerOptions.Web).GetProperty("estimatedMonths")[1];
        Assert.Equal(JsonValueKind.Number, json.GetProperty("returnPct").ValueKind);
    }

    [Fact]
    public void AConfirmedMonthHasNoSecondRate()
    {
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10)];
        Assert.Empty(One(Build(rows, [Held(10, 90, 100)], March, Market(March, Prices(11, 12, 9)))).EstimatedMonths);
        var market = Market(March, Prices(11, 12, 9)) with
        {
            IncomeMonths = new Dictionary<string, IReadOnlySet<string>> { ["ABC3"] = new HashSet<string> { "2025-01", "2025-03" } }
        };
        var report = Build(rows, [Held(10, 90, 100)], March, market);
        Assert.Equal([10m, null, -25m], report.Instruments.Single().Points.Select(p => p.ReturnPct));
        Assert.Equal("2025-02", Assert.Single(One(report).EstimatedMonths).Month);
    }

    [Fact]
    public void AMonthWithoutACloseHasNoRateAndDoesNotHideTheOthers()
    {
        var end = new DateOnly(2025, 6, 30);
        var report = Build([Tx("b", "2025-01-01", "Compra", 10, 10)], [Held(10, 90, 100)], end,
            Market(end, Prices(11, 12, 0, 10, 8, 9), incomeUnavailable: true));
        // The rate of April would carry the change of two months.
        Assert.Equal(["2025-01", "2025-02", "2025-05", "2025-06"], One(report).EstimatedMonths.Select(m => m.Month));
        Assert.Equal([null, null], report.Instruments.Single().Points.Where(p => p.Input.Month is "2025-03" or "2025-04").Select(p => p.ReturnPct));
    }

    [Fact]
    public void ABlockedMonthDoesNotHideTheLaterOnes()
    {
        var end = new DateOnly(2025, 5, 31);
        // Everything is sold for nothing in February, a loss the cumulative rate cannot be chained through.
        PortfolioTransaction[] rows = [Tx("b", "2025-01-01", "Compra", 10, 10), Tx("v", "2025-02-10", "Venda", 10, 1e-28),
            Tx("c", "2025-03-03", "Compra", 10, 10)];
        var item = One(Build(rows, [Held(10, 90, 100)], end, Market(end, Prices(11, 12, 10, 12, 9), incomeUnavailable: true)));
        Assert.Equal((null, "invalid_rate", "2025-02"), (item.LinkedPct, item.Blocker, item.BlockerMonth));
        Assert.Equal(["2025-01", "2025-03", "2025-04", "2025-05"], item.EstimatedMonths.Select(m => m.Month));
    }

    [Fact]
    public void MonthsCarriedAtCostAreNotPublished()
    {
        PortfolioTransaction[] rows =
        [
            Tx("b", "2025-01-01", "Compra", 10, 10), Tx("s", "2025-02-02", "Desdobramento", 0, 0) with { EventFactor = 2 }
        ];
        var market = Market(March, Prices(5, 5, 5), raw: false, incomeUnavailable: true) with
        {
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>> { ["ABC3"] = [new(new DateOnly(2025, 2, 2), 2)] }
        };
        var item = One(Build(rows, [Held(20, 130, 100)], March, market));
        Assert.True(item.Estimates["split_cost"] > 0);
        Assert.NotNull(item.LinkedPct);
        Assert.Empty(item.EstimatedMonths);
    }

    [Fact]
    public void AReportKeptBeforeTheEstimatedMonthsIsStillRead()
    {
        var item = JsonSerializer.Deserialize<ManagementInstrument>(
            """{"Key":"ABC3","LinkedPct":1,"LinkedQuality":"verified","From":"2025-01","Months":1,"Estimates":{},"Blocker":null,"BlockerMonth":null}""")!;
        Assert.Empty(item.EstimatedMonths);
    }
}
