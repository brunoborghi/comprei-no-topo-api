using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// Maturity and interest paid along the way come from the contract.
public class FixedIncomeFlowTests
{
    const string Owner = "owner";
    static readonly DateOnly Start = new(2026, 1, 5), Mid = new(2026, 6, 15), Today = new(2026, 11, 30);
    static readonly ConsolidationTime Time = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero), Today);
    static readonly YieldCurveConfig Fixed = new("prefixado", 12);

    static readonly Dictionary<DateOnly, double> Cdi = Enumerable.Range(0, Today.DayNumber - Start.DayNumber + 1)
        .Select(Start.AddDays).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => 0.05);

    static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd");

    static PortfolioTransaction Row(string ticker, DateOnly day, double amount, string type = "Compra",
        YieldCurveConfig? curve = null)
    {
        // A payment row carries neither the contract nor its terms.
        var payment = type is "Rendimento" or "Amortização";
        return new($"{ticker}-{Iso(day)}-{type}", Owner, Iso(day),
            type == "Rendimento" ? "Renda" : type == "Amortização" ? "Evento corporativo" : "Negociação", type, ticker,
            "Renda Fixa", null, null, amount, 0, "Confirmado", "", CustomProductId: payment ? null : "p",
            YieldCurve: payment ? null : curve ?? Fixed);
    }

    static CustomProduct Product(string code, string? payments = null, string? maturity = null, string owner = Owner) =>
        new("p", owner, code, code, "Debênture", "Emissor", "prefixado", 12, Maturity: maturity, Payments: payments);

    static ConsolidationMarketContext Market(params CustomProduct[] products) => new(AsOfDate: Today,
        HistoricalDailyCdiPct: Cdi, DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [("UNRELATED", Today)] = 1 },
        Products: products.Length == 0 ? null : products);

    static PortfolioAsset Position(IEnumerable<PortfolioTransaction> rows, params CustomProduct[] products) =>
        PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, Market(products)).Single();

    static PortfolioTransaction[] Paper(string ticker = "DEB-X", double coupon = 50) =>
        [Row(ticker, Start, 1000), Row(ticker, Mid, coupon, "Rendimento")];

    [Fact]
    public void TheRegistrationTakesMaturityLiquidityAndPaymentsAndRefusesWhatItCannotRead()
    {
        CreateCustomProduct Ask(string? maturity = null, string? liquidity = null, string? payments = null) =>
            new("p", "DEB-X", "Debênture X", "Debênture", "Emissor", "prefixado", 12,
                Maturity: maturity, Liquidity: liquidity, Payments: payments);

        Assert.True(Ask().IsValid());
        Assert.True(Ask("2030-01-15", "vencimento", "juros_periodicos").IsValid());
        Assert.True(Ask("2030-01-15", "2027-01-15", "bullet").IsValid());
        Assert.True(Ask(liquidity: "diaria").IsValid());

        Assert.False(Ask("15/01/2030").IsValid());
        Assert.False(Ask("2030-02-30").IsValid());
        Assert.False(Ask(liquidity: "quando der").IsValid());
        Assert.False(Ask(liquidity: "2027-13-01").IsValid());
        Assert.False(Ask(payments: "mensal").IsValid());
        Assert.True(Ask(payments: "amortizacao").IsValid());
        // Redeemable only at a maturity nobody stated, or only after it.
        Assert.False(Ask(liquidity: "vencimento").IsValid());
        Assert.False(Ask("2030-01-15", "2030-01-16").IsValid());
    }

    [Fact]
    public void InterestPaidLeavesTheBalanceOnlyWhenTheContractPaysInterest()
    {
        var bullet = Position(Paper(), Product("DEB-X"));
        Assert.Equal(Position([Row("DEB-X", Start, 1000)], Product("DEB-X")).BalanceBrl, bullet.BalanceBrl);
        // A silent contract, a bullet one and no contract at all keep today's numbers.
        foreach (var same in new[] { Position(Paper(), Product("DEB-X", "bullet")), Position(Paper()) })
            Assert.Equal((bullet.BalanceBrl, bullet.InvestedBrl, bullet.NetBalanceBrl, bullet.EstimatedIrBrl),
                (same.BalanceBrl, same.InvestedBrl, same.NetBalanceBrl, same.EstimatedIrBrl));

        var paying = Position(Paper(), Product("DEB-X", "juros_periodicos"));
        // The 50 left in June and stopped compounding: a little more than 50 is missing.
        Assert.InRange(bullet.BalanceBrl - paying.BalanceBrl, 50.01, 54);
        Assert.Equal(1000, paying.InvestedBrl);
        Assert.Equal(Math.Round(paying.BalanceBrl - 1000, 2), paying.GrossProfitBrl);
        Assert.True(paying.EstimatedIrBrl < bullet.EstimatedIrBrl);
        Assert.Null(paying.Pricing!.Reason);

        // A contract of another owner or another ticker says nothing about this position.
        Assert.Equal(bullet.BalanceBrl, Position(Paper(), Product("DEB-X", "juros_periodicos", owner: "other")).BalanceBrl);
        Assert.Equal(bullet.BalanceBrl, Position(Paper(), Product("DEB-Z", "juros_periodicos")).BalanceBrl);

        // Interest beyond what the paper holds empties it, as a redemption of the same size does.
        Assert.Empty(PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, Paper(coupon: 5000), null,
            Market(Product("DEB-X", "juros_periodicos"))));
        Assert.Empty(PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner,
            [Row("DEB-X", Start, 1000), Row("DEB-X", Mid, 5000, "Venda")], null, Market(Product("DEB-X"))));
    }

    [Fact]
    public void TheContractMaturityHoldsTheValueUnlessTheHolderSetAnother()
    {
        var rows = new[] { Row("DEB-X", Start, 1000) };
        Assert.Null(Position(rows, Product("DEB-X")).Pricing!.Maturity);

        var running = Position(rows, Product("DEB-X", maturity: "2030-01-15"));
        Assert.Equal((null, "2030-01-15"), (running.Pricing!.Reason, running.Pricing.Maturity));
        Assert.True(running.BalanceBrl > 1000);

        var due = Position(rows, Product("DEB-X", maturity: Iso(Today)));
        Assert.Equal(("matured", Iso(Today)), (due.Pricing!.Reason, due.Pricing.Maturity));
        Assert.Equal(0, due.BalanceBrl);

        // A contract of another owner, or registered under another ticker, sets no date.
        Assert.Null(Position(rows, Product("DEB-X", maturity: Iso(Today), owner: "other")).Pricing!.Maturity);
        Assert.Null(Position(rows, Product("DEB-Z", maturity: Iso(Today))).Pricing!.Maturity);

        // A date the holder set on the valuation wins over the contract.
        var held = running with { Pricing = running.Pricing with { Maturity = "2031-06-30" } };
        var kept = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows,
            new Dictionary<string, PortfolioAsset>(StringComparer.OrdinalIgnoreCase) { ["DEB-X"] = held },
            Market(Product("DEB-X", maturity: Iso(Today)))).Single();
        Assert.Equal((null, "2031-06-30"), (kept.Pricing!.Reason, kept.Pricing.Maturity));
    }

    static PortfolioTransaction[] Amortized(double amount = 200) =>
        [Row("DEB-X", Start, 1000), Row("DEB-X", Mid, amount, "Amortização")];

    [Fact]
    public void PrincipalPaidBackLeavesBothTheBalanceAndTheCost()
    {
        var plain = Position([Row("DEB-X", Start, 1000)], Product("DEB-X"));
        var amortized = Position(Amortized(), Product("DEB-X", "amortizacao"));
        Assert.InRange(plain.BalanceBrl - amortized.BalanceBrl, 200.01, 215);
        Assert.Equal(800, amortized.InvestedBrl);
        Assert.Equal(Math.Round(amortized.BalanceBrl - 800, 2), amortized.GrossProfitBrl);
        Assert.Null(amortized.Pricing!.Reason);

        // A redemption of the same size leaves the same balance and gives up part of the gain. This one gives up none.
        var sold = Position([Row("DEB-X", Start, 1000), Row("DEB-X", Mid, 200, "Venda")], Product("DEB-X"));
        Assert.Equal(sold.BalanceBrl, amortized.BalanceBrl, 2);
        Assert.True(amortized.InvestedBrl < sold.InvestedBrl);
        Assert.True(amortized.GrossProfitBrl > sold.GrossProfitBrl);

        // Only a contract that amortizes reads the row. Any other leaves the paper as it was.
        foreach (var other in new[] { Product("DEB-X"), Product("DEB-X", "juros_periodicos"), Product("DEB-Z", "amortizacao"),
            Product("DEB-X", "amortizacao", owner: "other") })
        {
            var same = Position(Amortized(), other);
            Assert.Equal((plain.BalanceBrl, plain.InvestedBrl), (same.BalanceBrl, same.InvestedBrl));
        }

        // A paper that amortizes pays interest too.
        var both = Position([.. Amortized(), Row("DEB-X", Mid.AddDays(30), 20, "Rendimento")], Product("DEB-X", "amortizacao"));
        Assert.InRange(amortized.BalanceBrl - both.BalanceBrl, 20.01, 22);
        Assert.Equal(800, both.InvestedBrl);

        // More principal than the paper holds is not valued.
        Assert.Equal("unmatched_withdrawal", Position(Amortized(1500), Product("DEB-X", "amortizacao")).Pricing!.Reason);
    }

    [Fact]
    public void TheSeriesReadPrincipalPaidBackAsMoneyLeavingNotAsReturn()
    {
        var contract = Product("DEB-X", "amortizacao");
        var held = Position(Amortized(), contract);

        var daily = Daily(Amortized(), contract);
        Assert.Empty(daily.Months.SelectMany(m => m.Blockers.Keys));
        Assert.Equal((double)Daily([Row("DEB-X", Start, 1000)], Product("DEB-X")).Months[^1].LinkedPct!.Value,
            (double)daily.Months[^1].LinkedPct!.Value, 6);
        Assert.Equal(held.BalanceBrl, (double)daily.Months[^1].ClosingBalanceBrl!.Value, 0);
        Assert.Contains("unsupported_flow", Daily(Amortized(), Product("DEB-X")).Months.SelectMany(m => m.Blockers.Keys));

        var plain = Monthly([Row("DEB-X", Start, 1000)], Product("DEB-X")).Points.Single(p => p.Input.Month == "2026-06");
        var points = Monthly(Amortized(), contract).Points;
        var june = points.Single(p => p.Input.Month == "2026-06");
        Assert.Equal((-200m, 800m, 0m), (june.Input.Flow, june.Input.Capital, june.Input.Income));
        Assert.Equal((double)plain.ReturnPct!.Value, (double)june.ReturnPct!.Value, 1);
        Assert.Equal(held.BalanceBrl, (double)points[^1].Input.Balance!.Value, 2);
        // Without the contract the month has a row nobody can read.
        Assert.Null(Monthly(Amortized(), Product("DEB-X")).Points.Single(p => p.Input.Month == "2026-06").ReturnPct);
    }

    static DailyTwr Daily(PortfolioTransaction[] rows, params CustomProduct[] products)
    {
        var market = Market(products);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, market);
        var income = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(rows, assets, Today, market);
        return DailyTwr.Build(rows, Today, market, income)!;
    }

    [Fact]
    public void TheDailySeriesCountsInterestOnceAsIncomeAndNotAsBalance()
    {
        var plain = Daily([Row("DEB-X", Start, 1000)], Product("DEB-X"));
        var paying = Daily(Paper(), Product("DEB-X", "juros_periodicos"));
        Assert.Empty(paying.Months.SelectMany(m => m.Blockers.Keys));
        Assert.All(paying.Months, m => Assert.True(m.ReturnPct > 0));
        // The paper returns what the same contract returns without paying: the interest only changed hands.
        Assert.Equal((double)plain.Months[^1].LinkedPct!.Value, (double)paying.Months[^1].LinkedPct!.Value, 6);
        var held = Position(Paper(), Product("DEB-X", "juros_periodicos"));
        Assert.Equal(held.BalanceBrl, (double)paying.Months[^1].ClosingBalanceBrl!.Value, 0);

        // Without the contract the row is what it was: an income row the series does not take.
        Assert.Contains("unsupported_flow", Daily(Paper(), Product("DEB-X")).Months.SelectMany(m => m.Blockers.Keys));
    }

    static ReturnSeries Monthly(PortfolioTransaction[] rows, params CustomProduct[] products)
    {
        var market = Market(products);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, market);
        return PortfolioConsolidationEngine.BuildConsolidatedSummary(Time, rows, assets, marketContext: market)
            .Returns!.Instruments.Single();
    }

    [Fact]
    public void TheMonthlySeriesClosesTheMonthOfThePaymentWithoutIt()
    {
        var plain = Monthly([Row("DEB-X", Start, 1000)], Product("DEB-X")).Points;
        var paying = Monthly(Paper(), Product("DEB-X", "juros_periodicos")).Points;
        Assert.All(paying, p => Assert.Contains(p.Input.Source, new[] { "contract_curve", "curve" }));
        var june = paying.Single(p => p.Input.Month == "2026-06");
        var before = plain.Single(p => p.Input.Month == "2026-06");
        Assert.Equal(50m, june.Input.Income);
        Assert.InRange(before.Input.Balance!.Value - june.Input.Balance!.Value, 50m, 50.5m);
        // Balance down by the interest, income up by it: the month returns what the contract yields,
        // less what the interest would have earned in the rest of the month.
        Assert.InRange((double)(before.ReturnPct!.Value - june.ReturnPct!.Value), 0, 0.03);
        Assert.Equal((double)Position(Paper(), Product("DEB-X", "juros_periodicos")).BalanceBrl,
            (double)paying[^1].Input.Balance!.Value, 2);
    }

    [Fact]
    public void TheClassReturnDoesNotReadInterestPaidAsALoss()
    {
        // The class return never took income rows into its balances, and needs no change for that.
        double Class(PortfolioTransaction[] rows, params CustomProduct[] products)
        {
            var market = Market(products);
            var assets = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, market);
            return PortfolioProfitabilityEngine.ComputeFixedIncomeClassTwrPct(assets, rows, Today, market)!.Value;
        }
        var plain = Class([Row("DEB-X", Start, 1000)], Product("DEB-X"));
        Assert.Equal(plain, Class(Paper(), Product("DEB-X", "juros_periodicos")), 2);
    }
}
