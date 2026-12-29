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

    static CustomProduct Taxed(string payments, string? regime = null, bool? iof = null) =>
        Product("DEB-X", payments) with { TaxRegime = regime, Iof = iof };

    static FixedIncomePayment Paid(CustomProduct product, params PortfolioTransaction[] rows) =>
        Position(rows, product).FixedIncome!.Payments!.Single();

    [Fact]
    public void InterestPaidIsTaxedOnTheDayItIsPaidByTheTermsOfTheContract()
    {
        // 161 days: 22.5% of the 50.
        var interest = Paid(Taxed("juros_periodicos"), Paper());
        Assert.Equal((Mid, "Rendimento", 50d, 0d, 50d), (interest.Day, interest.Type, interest.PaidBrl, interest.PrincipalBrl, interest.IncomeBrl));
        Assert.Equal((22.5, 11.25, 0d, 38.75),
            (interest.EstimatedIrRatePct, interest.EstimatedIrBrl, interest.EstimatedIofBrl, interest.EstimatedNetBrl));

        Assert.Equal((0d, 0d, 50d), Paid(Taxed("juros_periodicos", "isento"), Paper()) is var free
            ? (free.EstimatedIrRatePct, free.EstimatedIrBrl, free.EstimatedNetBrl) : default);

        // Ten days after the purchase IOF takes 66% first, and IR falls on what is left.
        var early = new[] { Row("DEB-X", Start, 1000), Row("DEB-X", Start.AddDays(10), 3, "Rendimento") };
        var charged = Paid(Taxed("juros_periodicos", iof: true), early);
        Assert.Equal((1.98, 0.23, 0.79), (charged.EstimatedIofBrl, charged.EstimatedIrBrl, charged.EstimatedNetBrl));
        Assert.Equal((0d, 0.68), Paid(Taxed("juros_periodicos", iof: false), early) is var none
            ? (none.EstimatedIofBrl, none.EstimatedIrBrl) : default);

        // Each deposit is taxed by its own age. The tax already paid is no part of the tax on what remains.
        var old = new DateOnly(2024, 1, 5);
        var mixed = Paid(Taxed("juros_periodicos"), Row("DEB-X", old, 1000), Row("DEB-X", Start, 1000), Row("DEB-X", Mid, 100, "Rendimento"));
        Assert.InRange(mixed.EstimatedIrRatePct, 15.01, 22.49);
        Assert.Equal(Math.Round(mixed.EstimatedIrBrl, 1), Math.Round(mixed.EstimatedIrRatePct, 1));

        // A contract that pays nothing on the way has no payment to report, and its ledger reads as before.
        foreach (var silent in new[] { Position(Paper(), Product("DEB-X")), Position([Row("DEB-X", Start, 1000)], Taxed("amortizacao")) })
        {
            Assert.Null(silent.FixedIncome!.Payments);
            Assert.DoesNotContain("payments", System.Text.Json.JsonSerializer.Serialize(silent.FixedIncome, System.Text.Json.JsonSerializerOptions.Web));
        }
    }

    [Fact]
    public void AnAmortizationIsPrincipalFirstAndTheRestIsTaxedIncome()
    {
        var part = Paid(Taxed("amortizacao"), Amortized());
        Assert.Equal((200d, 200d, 0d, 0d, 200d),
            (part.PaidBrl, part.PrincipalBrl, part.IncomeBrl, part.EstimatedIrBrl, part.EstimatedNetBrl));

        // 1000 of principal and 30 of the gain that came with it.
        var contract = Taxed("amortizacao");
        var whole = Position(Amortized(1030), contract);
        var payment = whole.FixedIncome!.Payments!.Single();
        Assert.Equal((1030d, 1000d, 30d), (payment.PaidBrl, payment.PrincipalBrl, payment.IncomeBrl));
        Assert.Equal((22.5, 6.75, 1023.25), (payment.EstimatedIrRatePct, payment.EstimatedIrBrl, payment.EstimatedNetBrl));
        Assert.Null(whole.Pricing!.Reason);
        Assert.Equal(0, whole.InvestedBrl);
        Assert.InRange(whole.BalanceBrl, 10, 30);
        Assert.Equal(whole.BalanceBrl, whole.GrossProfitBrl);
        // The same position held in units keeps no cost either.
        var units = Amortized(1030);
        units[0] = units[0] with { Quantity = 1, UnitPrice = 1000 };
        Assert.Equal((0d, whole.BalanceBrl), Position(units, contract) is var held ? (held.InvestedBrl, held.BalanceBrl) : default);

        Assert.Equal(0, Paid(Taxed("amortizacao", "isento"), Amortized(1030)).EstimatedIrBrl);
        // The series still read the whole amount as money that left.
        var daily = Daily(Amortized(1030), contract);
        Assert.Empty(daily.Months.SelectMany(m => m.Blockers.Keys));
        Assert.Equal((double)Daily([Row("DEB-X", Start, 1000)], Product("DEB-X")).Months[^1].LinkedPct!.Value,
            (double)daily.Months[^1].LinkedPct!.Value, 6);
        var june = Monthly(Amortized(1030), contract).Points.Single(p => p.Input.Month == "2026-06");
        Assert.Equal((-1030m, 0m), (june.Input.Flow, june.Input.Capital));
        Assert.NotNull(june.ReturnPct);
    }

    [Fact]
    public void APaperThatPaidEverythingBackLeavesTheBook()
    {
        var day = new DateOnly(2026, 1, 6);
        PortfolioTransaction[] rows = [Row("DEB-X", Start, 1000) with { Quantity = 1, UnitPrice = 1000 }, Row("DEB-X", day, 0, "Amortização")];
        var held = PortfolioConsolidationEngine.ConsolidatePositions(new(Time.Instant, day), Owner, rows, null,
            Market(Product("DEB-X", "amortizacao")) with { AsOfDate = day }).Single().BalanceBrl;
        rows[1] = rows[1] with { TotalBrl = held };
        Assert.Empty(PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, Market(Product("DEB-X", "amortizacao"))));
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
