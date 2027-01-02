using System.Text.Json;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class ObservedReturnsTests
{
    [Fact]
    public void PtaxNeverSkipsMissingBusinessDaysOrUsesFutureRates()
    {
        var april = new DateOnly(2026, 4, 30);
        Dictionary<DateOnly, double> rates = new() { [april] = 4.9886, [april.AddDays(5)] = 5 };
        for (int i = 0; i <= 3; i++)
            Assert.Equal((april, 4.9886m), ObservedReturns.PtaxSale(april.AddDays(i), rates)!.Value);
        Assert.Null(ObservedReturns.PtaxSale(april.AddDays(4), rates));
        rates[april] = double.NaN;
        Assert.Null(ObservedReturns.PtaxSale(april.AddDays(1), rates));
    }

    [Fact]
    public void QualityTracksMonthlyAndCumulativeEstimatesSeparately()
    {
        var series = ObservedReturns.Link("instrument", "ABC", [
            new("2026-01",100,100,100,100,0,null,null,"close"),
            new("2026-02",110,100,0,0,0,null,null,"close","ptax"),
            new("2026-03",120,100,0,0,0,null,null,"close"),
            new("2026-04",null,100,0,0,0,null,null,"close","ptax")
        ]);
        Assert.Equal(new[] { "verified", "estimated", "verified", "unavailable" }, series.Points.Select(x => x.Quality));
        Assert.Equal(new[] { "verified", "estimated", "estimated", "unavailable" }, series.Points.Select(x => x.LinkedQuality));
    }
    [Fact]
    public void MonthlyEvidenceRequiresExactMultiplicityAndMatchingPaidIncome()
    {
        var proof = new CorroboratedMonth("ABC11", "BRABC1CTF000", "2025-01",
            [new("2025-01-01", "2025-01-10", 1m, "fnet-test")], 100m, "20250131");
        var right = new IncomeRight("a", "1", 1, "ABC11", "Rendimento", "b3", null, "2025-01-01",
            "2025-01-02", "2025-01-10", 5, 1, 5, 0, 0, 5, "BRL", 1, null, null, 5, "paid", null, null, false);
        Assert.True(proof.Matches([right], 5));
        Assert.False(proof.Matches([], 0));
        Assert.False(proof.Matches([right, right], 10));
        Assert.False(proof.Matches([right with { UnitNative = 2 }], 5));
        Assert.False(proof.Matches([right with { PaymentDate = "2025-01-11" }], 5));
        Assert.False(proof.Matches([right], 6));
    }
    static PortfolioTransaction Tx(string id, string date, string type, double qty, double price, double fee = 0) =>
        new(id, "u", date, "Negociação", type, "ABC3", "Ações BR", qty, price, qty * price, fee, "Confirmado", "");
    [Fact]
    public void VerifiedPrefixIsIdenticalToFullRecalculationAcrossCorrections()
    {
        var prior = Build(Book, Market()).Returns!;
        var later = Tx("3", "2025-05-12", "Compra", 1, 12);
        foreach (var (rows, context) in new (PortfolioTransaction[], ConsolidationMarketContext)[]
        {
            ([..Book, later], Market()), ([Book[0]], Market()),
            ([Book[0], Book[1] with { Quantity = 2, TotalBrl = 20 }], Market()),
            (Book, Market(13)), (Book, Market()), ([], Market())
        })
        {
            var complete = Build(rows, context);
            var incremental = Build(rows, context, prior);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(complete with { UpdatedAt = "" }),
                System.Text.Json.JsonSerializer.Serialize(incremental with { UpdatedAt = "" }));
        }
        var appended = Build([.. Book, later], Market(), prior).Returns!;
        Assert.Same(prior.Portfolio.Points[0], appended.Portfolio.Points[0]);
        var corrected = Build([Book[0]], Market(), prior).Returns!;
        Assert.NotSame(prior.Portfolio.Points[1], corrected.Portfolio.Points[1]);
    }

    static readonly DateOnly End = new(2025, 6, 30);
    static readonly PortfolioTransaction[] Book = [Tx("1", "2025-01-01", "Compra", 10, 10), Tx("2", "2025-02-01", "Aporte", 5, 10)];
    static ConsolidationMarketContext Market(double march = 11)
    {
        var cdi = new Dictionary<DateOnly, double>();
        for (var d = new DateOnly(2025, 1, 1); d <= End; d = d.AddDays(1))
            if (FixedIncomeYieldEngine.IsBusinessDay(d) && d != new DateOnly(2025, 3, 10)) cdi[d] = 0;
        return new(AsOfDate: End, HistoricalDailyCdiPct: cdi,
            CorporateDividendsByTicker: new Dictionary<string, List<HistoricalDividendEvent>> { { "ABC3", [] } },
            MonthlyClosesByTicker: new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = new Dictionary<string, double> { { "2025-01", 10 }, { "2025-02", 10 }, { "2025-03", march }, { "2025-05", 12 }, { "2025-06", 13.2 } }
            }, RawCloseBasis: true);
    }
    static PortfolioConsolidatedSummary Build(PortfolioTransaction[] txs, ConsolidationMarketContext m, ReturnReport? prior = null)
        => PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, txs, [], marketContext: m, previous: prior);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(18)]
    [InlineData(27)]
    public void FreshImportsKeepMonthlyRevisionForSameDayTrades(int day)
    {
        var rows = new[] { 10000d, 0.01d, 0.02d, 0.07d, 0.13d, 0.29d }
            .Select((value, i) => Tx($"first-{i}", $"2025-01-{day:D2}", "Compra", 1, value)
                with
            { ExternalId = $"inv10:{i}" }).ToArray();
        var replay = rows.Select((t, i) => t with { Id = $"second-{rows.Length - i}" }).Reverse().ToArray();
        var first = Build(rows, Market()).Returns!;
        var second = Build(replay, Market()).Returns!;
        Assert.Equal(first.Revision, second.Revision);
        Assert.Equal(first.Portfolio.Points, second.Portfolio.Points);
    }

    [Fact]
    public void ConversionCarriesOriginalCostThroughPartialAndChainedExchanges()
    {
        var sale = Tx("s", "2025-02-01", "Venda", 4, 20) with { Group = "Conversão" };
        var buy = sale with { Id = "b", Type = "Compra", Ticker = "BBB3", Quantity = 8, UnitPrice = 10 };
        var next = buy with { Id = "s2", Type = "Venda", Date = "2025-03-01", TotalBrl = 99 };
        var received = next with { Id = "b2", Type = "Compra", Ticker = "CCC3", Quantity = 1 };
        PortfolioTransaction[] rows = [received, next, buy, sale, Book[0]];
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", rows);
        Assert.Equal(2, assets.Count);
        Assert.Equal(40, assets.Single(a => a.Ticker == "CCC3").InvestedBrl);
        Assert.Equal(60, assets.Single(a => a.Ticker == "ABC3").InvestedBrl);
        Assert.Equal(80, buy.TotalBrl);
        var point = Build(rows, Market()).Returns!.Instruments.Single(x => x.Key == "ABC3").Points[1];
        Assert.Equal("conversion_basis", point.Gap);
        Assert.Equal(0m, point.Input.Flow);
        Assert.Null(point.ReturnPct);
        var incomplete = Assert.Single(PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, "u", [Book[0], sale]));
        Assert.Equal(10, incomplete.Quantity);
        Assert.Equal("conversion_pending", incomplete.Pricing!.Reason);
    }

    [Fact]
    public void CoverageDoesNotLeakBetweenMonths()
    {
        var market = Market() with
        {
            IncomeMonths = new Dictionary<string, IReadOnlySet<string>>
            {
                ["ABC3"] = new HashSet<string> { "2025-01" }
            }
        };
        var points = Build(Book, market).Returns!.Instruments.Single().Points;
        Assert.NotNull(points[0].ReturnPct);
        Assert.Equal("income_coverage", points[1].Gap);
        Assert.Null(points[1].ReturnPct);
    }

    [Fact]
    public void FixedIncomeAccumulatesAcrossIdleMonthsWithoutCreatingMonthlyReturns()
    {
        var buy = Tx("buy", "2025-01-01", "Compra", 100, 1) with
        { Ticker = "RDB-TEST", AssetClass = "Renda Fixa", YieldCurve = new("pct_cdi", 100, "CDI") };
        PortfolioTransaction[] rows =
        [
            buy,
            buy with { Id = "exit", Date = "2025-02-28", Type = "Venda", Quantity = 110, TotalBrl = 110 },
            buy with { Id = "resume", Date = "2025-05-01" }
        ];
        var rates = Market().HistoricalDailyCdiPct!.ToDictionary();
        rates[new(2025, 3, 10)] = 0;
        rates[new(2025, 1, 3)] = 10;
        rates[new(2025, 5, 5)] = 5;
        var market = Market() with { HistoricalDailyCdiPct = rates };
        var report = Build(rows, market).Returns!;
        var series = Assert.Single(report.Instruments);
        Assert.Equal(10m, series.Points[1].LinkedPct);
        foreach (var point in series.Points.Skip(2).Take(2))
        {
            Assert.Null(point.ReturnPct);
            Assert.Equal(10m, point.LinkedPct);
            Assert.Null(point.CommonCdiPct);
            Assert.Equal("estimated", point.LinkedQuality);
        }
        Assert.Equal(5m, series.Points[4].ReturnPct);
        Assert.Equal(15.5m, series.Points[^1].LinkedPct);
        Assert.Null(report.Portfolio.Points[^1].LinkedPct);

        // An old stored prefix classified idle months as ordinary curve observations.
        var legacy = ObservedReturns.Link("instrument", buy.Ticker!, series.Points
            .Select(p => p.Input with { Source = "contract_curve", Estimate = "curve" }).ToList());
        Assert.Null(legacy.Points[^1].LinkedPct);
        var refreshed = Build(rows, market, report with { Instruments = [legacy] }).Returns!;
        Assert.Equal(report.Revision, refreshed.Revision);
        Assert.Equal(15.5m, refreshed.Instruments.Single().Points[^1].LinkedPct);
        Assert.Null(Build(rows, Market()).Returns!.Instruments.Single().Points[^1].LinkedPct);
    }

    [Fact]
    public void InactiveMonthDoesNotBridgeMissingDataOrAnActualCashFlow()
    {
        var exit = new ReturnInput("2025-01", 0, 0, -110, 0, 0, 1, null, "contract_curve");
        var idle = new ReturnInput("2025-02", 0, 0, 0, 0, 0, 1, null, "closed");
        var resumed = new ReturnInput("2025-03", 105, 100, 100, 100, 0, 1, null, "contract_curve");
        var start = new ReturnInput("2024-12", 100, 100, 100, 100, 0, 1, null, "contract_curve");
        foreach (var invalid in new[] { idle with { Income = 1 }, idle with { Flow = -5 },
            idle with { WeightedFlow = -1 }, idle with { Balance = null }, idle with { Capital = null },
            idle with { Gap = "missing_close" }, idle with { Income = null } })
            Assert.Null(ObservedReturns.Link("instrument", "RDB", [start, exit, invalid, resumed]).Points[^1].LinkedPct);
        Assert.Null(ObservedReturns.Link("instrument", "RDB", [start, exit, resumed]).Points[^1].LinkedPct);
        Assert.Null(ObservedReturns.Link("instrument", "RDB", [exit, idle, resumed]).Points[^1].LinkedPct);
    }

    [Fact]
    public void StatementRoundingOnlyAppliesToOneCentAcrossTheEntireNubankHistory()
    {
        var row = Book[1] with { Ticker = "RDB-NU-FII", ExternalId = "nubank-rdb:RDB-NU-FII:2022-10-14:1" };
        Assert.False(FixedIncomeYieldEngine.BlocksValuation(0.01, [row]));
        Assert.True(FixedIncomeYieldEngine.BlocksValuation(0.02, [row]));
        Assert.True(FixedIncomeYieldEngine.BlocksValuation(0.01, [row, row with { ExternalId = null }]));
        Assert.True(FixedIncomeYieldEngine.BlocksValuation(0.01, [row with { Ticker = "RDB-NU-CLT" }]));
    }

    [Fact]
    public void UncoveredWithdrawalCannotBorrowFromLaterDeposits()
    {
        var transactions = new List<PortfolioTransaction> { Tx("w", "2025-01-01", "Venda", 1, 50), Book[1] };
        var result = FixedIncomeYieldEngine.ComputeDetailedAccrual(transactions, new("prefixado", 0, ""), End);
        Assert.Equal(50, result.UnmatchedWithdrawalBrl);
        Assert.Equal(50, result.RemainingPrincipalBrl);
    }

    [Fact]
    public void DatedPensionDoesNotFillAdjacentMonths()
    {
        var tx = Book[0] with { AssetClass = "Previdência / Outros" };
        var pricing = new PricingBasis("manual", "2025-06-30", 120, 100, null, 2, null,
            [new PricingRevision(1, "Plano", null, 105, 105, "manual", "2025-02-28", null, null)]);
        var asset = new PortfolioAsset("a", "u", "ABC3", "Plano", tx.AssetClass, "Outros", "BRL", 10, 10, 12, 1, 120, 100, Pricing: pricing);
        var points = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [tx], [asset], End, Market()).Returns!.Instruments.Single().Points;
        Assert.Equal(105m, points[1].Input.Balance);
        Assert.Null(points[2].Input.Balance);
        Assert.Equal(120m, points[^1].Input.Balance);
    }

    [Fact]
    public void FlowAndMissingObservations()
    {
        var result = Build(Book, Market());
        var report = result.Returns!;
        var points = report.Portfolio.Points;
        Assert.Equal(150m, points[1].Input.Balance);
        Assert.Equal(50m, points[1].Input.Flow);
        Assert.Equal(50m, points[1].ChangeBrl);
        Assert.Equal(0m, points[1].ReturnPct);
        Assert.Equal(0m, points[1].Input.CdiPct);
        Assert.Equal(10m, points[2].ReturnPct);
        Assert.Null(points[2].Input.CdiPct);
        Assert.Null(points[3].Input.Balance);
        Assert.Null(points[4].ReturnPct);
        Assert.Equal(10m, points[5].ReturnPct);
        Assert.Null(result.TotalProfitabilityPct);
        Assert.Equal(2, report.Portfolio.Windows.Count);
        Assert.Equal("2025-06", report.Portfolio.Windows.Last().From);
        Assert.Equal(6, Assert.Single(report.Instruments).Points.Count);
        Assert.Equal(6, Assert.Single(report.Classes).Points.Count);
        var legacy = FirestorePortfolioRepository.PackReturns(report with { QualityVersion = 0 });
        Assert.Null(FirestorePortfolioRepository.UnpackReturns(legacy));
        var backup = FirestorePortfolioRepository.PackReturns(report);
        var restored = FirestorePortfolioRepository.UnpackReturns(backup)!;
        Assert.Equal(JsonSerializer.Serialize(report), JsonSerializer.Serialize(restored));
        if (Environment.GetEnvironmentVariable("RETURN_EXAMPLE") is { } path)
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    [Fact]
    public void CorrectionInvalidatesSuffixAndRollbackRestoresPoints()
    {
        var before = Build(Book, Market()).Returns!;
        var changed = Build(Book, Market(12), before);
        var full = Build(Book, Market(12));
        Assert.Same(before.Portfolio.Points[1], changed.Returns!.Portfolio.Points[1]);
        Assert.NotSame(before.Portfolio.Points[2], changed.Returns.Portfolio.Points[2]);
        Assert.Equal(20m, changed.Returns.Portfolio.Points[2].ReturnPct);
        Assert.NotEqual(before.Revision, changed.Returns.Revision);
        Assert.Equal(JsonSerializer.Serialize(full.Returns), JsonSerializer.Serialize(changed.Returns));
        var rollback = ObservedReturns.Project(changed, before);
        Assert.Equal(10m, rollback.Returns!.Portfolio.Points[2].ReturnPct);
    }

    [Fact]
    public void SaleFeeIncomeAndClosure()
    {
        var market = Market() with { AsOfDate = new(2025, 3, 31) };
        var income = Tx("d", "2025-02-10", "Dividendo", 1, 4);
        var result = Build([Book[0],Tx("sell","2025-02-28","Venda",5,10,1),income,income,
            Tx("close","2025-03-31","Venda",5,11)], market);
        var points = result.Returns!.Portfolio.Points;
        Assert.Equal(50m, points[1].Input.Capital);
        Assert.Equal(4m, points[1].Input.Income);
        Assert.Equal(3m, points[1].ResultBrl);
        Assert.Equal(3m, points[1].ReturnPct);
        Assert.Equal(0m, points[2].Input.Balance);
        Assert.Equal(10m, points[2].ReturnPct);
    }

    [Fact]
    public void ContractDoesNotInventMissingRatesOrManualHistory()
    {
        var buy = Book[0] with { AssetClass = "Renda Fixa", YieldCurve = new("pct_cdi", 100) };
        var series = Build([buy], Market()).Returns!.Portfolio.Points;
        Assert.Equal(100m, series[0].Input.Balance);
        Assert.Null(series[2].Input.Balance);
        Assert.Null(series[3].Input.Balance);
        var manual = buy with { AssetClass = "Previdência / Outros", YieldCurve = null };
        Assert.All(Build([manual], Market()).Returns!.Portfolio.Points, p => Assert.Null(p.Input.Balance));
    }
    [Fact]
    public void UnknownIncomeAndUnverifiedAdjustmentsNeverBecomeTotalReturn()
    {
        var ctx = Market() with { CorporateDividendsByTicker = null };
        var point = Build(Book, ctx).Returns!.Portfolio.Points[1];
        Assert.Null(point.Input.Income);
        Assert.Null(point.ReturnPct);
        var manual = Tx("d", "2025-02-10", "Dividendo", 1, 4);
        var ambiguous = Build([.. Book, manual], Market() with { RawCloseBasis = false }).Returns!.Portfolio.Points[1];
        Assert.Equal("unknown_basis", ambiguous.Gap);
        Assert.Null(ambiguous.ReturnPct);
    }

    [Fact]
    public void MissingTradeFxIsNotReplacedWithMonthEndAndPartialStartIsComparedFromThePurchase()
    {
        var usd = Book[0] with { Currency = "USD", AssetClass = "Stocks EUA" };
        var ctx = Market() with { MonthlyUsdBrl = new Dictionary<string, double> { { "2025-01", 5 } } };
        var point = Build([usd], ctx).Returns!.Portfolio.Points[0];
        Assert.Null(point.Input.Capital);
        Assert.Null(point.ReturnPct);
        var mid = Build([Book[0] with { Date = "2025-01-20" }], Market()).Returns!.Portfolio;
        Assert.Equal(0m, mid.Points[0].CommonCdiPct);
        Assert.Equal("2025-01", mid.Windows[0].From);
    }

    [Fact]
    public void FxSplitAndUnknownBasis()
    {
        var usd = Book[0] with { Currency = "USD", AssetClass = "Stocks EUA", TotalBrl = 500 };
        var m = Market() with { MonthlyUsdBrl = new Dictionary<string, double> { { "2025-01", 5 }, { "2025-02", 6 } } };
        var usdPoints = Build([usd], m).Returns!.Portfolio.Points;
        Assert.Equal(20m, usdPoints[1].ReturnPct);
        Assert.Null(usdPoints[2].ReturnPct);
        var split = Tx("s", "2025-02-02", "Desdobramento", 0, 0) with { EventFactor = 2 };
        var closes = new Dictionary<string, IReadOnlyDictionary<string, double>>
        {
            ["ABC3"] = new Dictionary<string, double> { { "2025-01", 10 }, { "2025-02", 5 } }
        };
        m = m with { MonthlyClosesByTicker = closes };
        Assert.Equal(0m, Build([Book[0], split], m).Returns!.Portfolio.Points[1].ReturnPct);
        Assert.Null(Build([Book[0], split], m with { RawCloseBasis = false }).Returns!.Portfolio.Points[1].ReturnPct);
        var zero = ObservedReturns.Link("portfolio", "BRL", [new("2025-01", 100, 0, 0, 0, 0, 0, null, "test")]);
        Assert.Equal("nonpositive_base", zero.Points.Single().Gap);
    }

    [Fact]
    public void CryptoCloseIsConvertedEvenWhenTheLedgerIsInReais()
    {
        static ReturnInput First(string ticker, ConsolidationMarketContext context, string currency = "BRL")
        {
            var buy = Book[0] with { Ticker = ticker, AssetClass = "Cripto", Quantity = 2, UnitPrice = currency == "USD" ? 100 : 500, TotalBrl = 1000, Currency = currency };
            var closes = new Dictionary<string, IReadOnlyDictionary<string, double>> { [ticker] = new Dictionary<string, double> { { "2025-01", 100 } } };
            return Build([buy], context with { MonthlyClosesByTicker = closes, RawCloseBasis = false }).Returns!
                .Instruments.Single().Points[0].Input;
        }
        var fx = Market() with { MonthlyUsdBrl = new Dictionary<string, double> { { "2025-01", 5 } } };
        var buyDay = Book[0] with { Ticker = "BTC", AssetClass = "Cripto", Quantity = 2, UnitPrice = 500, TotalBrl = 1000 };
        var point = Build([buyDay], fx with
        {
            MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>> { ["BTC"] = new Dictionary<string, double> { { "2025-01", 100 } } }
        }).Returns!.Instruments.Single().Points[0];
        Assert.Equal((1000m, "close_fx", null, 0m), (point.Input.Balance, point.Input.Source, point.Input.Gap, point.ReturnPct));
        Assert.Equal(point.Input with { FxEvidence = null }, First("BTC", fx) with { FxEvidence = null });

        var missing = First("BTC", Market());
        Assert.Equal((null, "missing_close"), (missing.Balance, missing.Gap));
        var local = First("BTC-BRL", fx);
        Assert.Equal((200m, "close"), (local.Balance, local.Source));
        var dollars = First("BTC", fx, "USD");
        Assert.Equal((1000m, "close_fx", null), (dollars.Balance, dollars.Source, dollars.Estimate));
    }

    [Fact]
    public void AdjustedClosesFollowReconciledQuantityEvents()
    {
        var buy = Tx("1", "2025-01-01", "Compra", 10, 10);
        var split = Tx("s", "2025-03-03", "Desdobramento", 0, 0) with { EventFactor = 2 };
        ConsolidationMarketContext Context(string ex, bool declared = true) => Market() with
        {
            RawCloseBasis = false,
            SplitAdjustedCloses = declared,
            MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = Enumerable.Range(1, 6).ToDictionary(m => $"2025-{m:D2}", _ => 5d)
            },
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>> { ["ABC3"] = [new(DateOnly.Parse(ex), 2)] }
        };
        List<ReturnPoint> Points(PortfolioTransaction[] rows, ConsolidationMarketContext context) =>
            Build(rows, context).Returns!.Instruments.Single().Points;

        var matched = Points([buy, split], Context("2025-03-03"));
        Assert.Equal(6, matched.Count);
        Assert.All(matched, p => Assert.Equal((100m, null, 0m), (p.Input.Balance, p.Input.Gap, p.ReturnPct)));
        Assert.Equal(new[] { "split_adjusted", "split_adjusted", null, null, null, null }, matched.Select(p => p.Input.Estimate));
        Assert.Equal("estimated", matched[^1].LinkedQuality);

        var unposted = Points([buy], Context("2025-03-03"));
        Assert.All(unposted, p => Assert.Equal((null, "split_basis"), (p.Input.Balance, p.Input.Gap)));

        var earlier = Points([buy], Context("2024-06-03"));
        Assert.All(earlier, p => Assert.Equal((50m, null, null), (p.Input.Balance, p.Input.Gap, p.Input.Estimate)));

        var legacy = Points([buy, split], Context("2025-03-03", declared: false));
        Assert.Equal((50m, null, null), (legacy[0].Input.Balance, legacy[0].Input.Gap, legacy[0].Input.Estimate));
        Assert.All(legacy.Skip(2), p => Assert.Equal((null, "split_basis"), (p.Input.Balance, p.Input.Gap)));

        var raw = Points([buy, split], Context("2025-03-03") with { RawCloseTickers = new HashSet<string> { "ABC3" } });
        Assert.Equal(new decimal?[] { 50, 50, 100, 100, 100, 100 }, raw.Select(p => p.Input.Balance));
        Assert.All(raw, p => Assert.Equal((null, null), (p.Input.Gap, p.Input.Estimate)));
    }

    [Fact]
    public void TradedPricesAreRecognisedAroundTheEventAndNeedNoFactor()
    {
        var buy = Tx("1", "2025-01-02", "Compra", 10, 15);
        var split = Tx("2", "2025-03-06", "Desdobramento", 0, 0) with { EventFactor = 3 };
        ConsolidationMarketContext Context(double before, double after, params HistoricalSplitEvent[] feed) => Market() with
        {
            RawCloseBasis = false,
            SplitAdjustedCloses = true,
            MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = Enumerable.Range(1, 6).ToDictionary(m => $"2025-{m:D2}", m => m < 3 ? before : after)
            },
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>> { ["ABC3"] = [.. feed] }
        };
        List<ReturnPoint> Points(PortfolioTransaction[] rows, ConsolidationMarketContext context) =>
            Build(rows, context).Returns!.Instruments.Single().Points;

        // The feed lost the old event. The ledger entry and the traded prices are enough.
        var ledgerOnly = Points([buy, split], Context(15, 5));
        Assert.All(ledgerOnly, p => Assert.Equal((150m, null, null, 0m), (p.Input.Balance, p.Input.Gap, p.Input.Estimate, p.ReturnPct)));

        var both = Points([buy, split], Context(15, 5, new HistoricalSplitEvent(new(2025, 3, 3), 3)));
        Assert.All(both, p => Assert.Equal((150m, null, null), (p.Input.Balance, p.Input.Gap, p.Input.Estimate)));

        // A market event the ledger never posted leaves the quantity wrong from then on.
        var unposted = Points([buy], Context(15, 5, new HistoricalSplitEvent(new(2025, 3, 3), 3)));
        Assert.Equal(new decimal?[] { 150, 150, null, null, null, null }, unposted.Select(p => p.Input.Balance));
        Assert.All(unposted.Skip(2), p => Assert.Equal("split_basis", p.Input.Gap));

        // The ledger says three and the prices did not move: the feed restated them.
        var adjusted = Points([buy, split], Context(5, 5, new HistoricalSplitEvent(new(2025, 3, 3), 3)));
        Assert.All(adjusted, p => Assert.Equal((150m, null), (p.Input.Balance, p.Input.Gap)));
        Assert.Equal("split_adjusted", adjusted[0].Input.Estimate);
    }

    [Fact]
    public void EventAfterAFullExitRestatesTheEarlierHoldingPeriod()
    {
        PortfolioTransaction[] rows = [Tx("1", "2025-01-02", "Compra", 10, 5), Tx("2", "2025-02-27", "Venda", 10, 5),
            Tx("3", "2025-05-02", "Compra", 4, 5)];
        var context = Market() with
        {
            RawCloseBasis = false,
            SplitAdjustedCloses = true,
            MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = Enumerable.Range(1, 6).ToDictionary(m => $"2025-{m:D2}", _ => 2.5d)
            },
            CorporateSplitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>> { ["ABC3"] = [new(new(2025, 4, 1), 2)] }
        };
        var points = Build(rows, context).Returns!.Instruments.Single().Points;
        Assert.Equal((50m, "split_adjusted", null), (points[0].Input.Balance, points[0].Input.Estimate, points[0].Input.Gap));
        Assert.Equal((10m, null, null), (points[^1].Input.Balance, points[^1].Input.Estimate, points[^1].Input.Gap));
    }

    [Fact]
    public void FeedRangeAndFeedFailureDecideAnUnpairedLedgerEvent()
    {
        // The dollar quote is adjusted and the feed range starts after the split of the ledger.
        PortfolioTransaction[] rows = [Tx("1", "2025-01-02", "Compra", 10, 5), Tx("2", "2025-03-06", "Desdobramento", 0, 0) with { EventFactor = 2 }];
        var context = Market() with
        {
            RawCloseBasis = false,
            SplitAdjustedCloses = true,
            MonthlyClosesByTicker = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["ABC3"] = Enumerable.Range(1, 6).ToDictionary(m => $"2025-{m:D2}", _ => 2.5d)
            }
        };
        var blocked = Build(rows, context).Returns!.Instruments.Single().Points;
        Assert.Equal("split_basis", blocked[0].Input.Gap);

        var covered = Build(rows, context with
        {
            SplitCoverageFrom = new Dictionary<string, DateOnly> { ["ABC3"] = new(2025, 4, 1) }
        }).Returns!.Instruments.Single().Points;
        Assert.Equal((50m, "split_adjusted", null), (covered[0].Input.Balance, covered[0].Input.Estimate, covered[0].Input.Gap));
        Assert.Equal((50m, null, null), (covered[^1].Input.Balance, covered[^1].Input.Estimate, covered[^1].Input.Gap));

        // With the feed down the range proves nothing.
        var failed = Build(rows, context with
        {
            SplitCoverageFrom = new Dictionary<string, DateOnly> { ["ABC3"] = new(2025, 4, 1) },
            SplitFeedFailed = new HashSet<string> { "ABC3" }
        }).Returns!.Instruments.Single().Points;
        Assert.NotEqual("split_adjusted", failed[0].Input.Estimate);
    }
}
