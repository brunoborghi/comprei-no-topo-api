using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

// What a fixed income position does comes from its contract, not from its name.
public class FixedIncomeContractTests
{
    const string Owner = "owner";
    static readonly DateOnly Start = new(2026, 1, 5), Today = new(2026, 11, 30);
    static readonly ConsolidationTime Time = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero), Today);

    static readonly Dictionary<DateOnly, double> Cdi = Enumerable.Range(0, Today.DayNumber - Start.DayNumber + 1)
        .Select(Start.AddDays).Where(FixedIncomeYieldEngine.IsBusinessDay).ToDictionary(d => d, _ => 0.05);

    static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd");

    static PortfolioTransaction Row(string ticker, DateOnly day, double amount, string? product = null,
        YieldCurveConfig? curve = null, string type = "Compra", string id = "") =>
        new($"{ticker}-{Iso(day)}{id}", Owner, Iso(day), "Negociação", type, ticker, "Renda Fixa", null, null, amount, 0,
            "Confirmado", "", CustomProductId: product, YieldCurve: curve);

    static CustomProduct Product(string id, string code, string curve = "pct_cdi", double rate = 110,
        string? regime = null, bool? iof = null, string owner = Owner) =>
        new(id, owner, code, code, "CDB", "Banco", curve, rate, regime, null, iof);

    static PortfolioAsset Position(IEnumerable<PortfolioTransaction> rows, params CustomProduct[] products) =>
        PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null,
            new ConsolidationMarketContext(AsOfDate: Today, HistoricalDailyCdiPct: Cdi,
                Products: products.Length == 0 ? null : products)).Single();

    [Fact]
    public void SecuritisedCreditIsFixedIncomeNotShares()
    {
        Assert.All(new[] { "CRI", "cra", "Debênture", "debentures", "CDB", "RDB" },
            name => Assert.Equal("Renda Fixa", PortfolioConstants.NormalizeAssetClass(name)));
        Assert.Equal("Ações BR", PortfolioConstants.NormalizeAssetClass("qualquer outra coisa"));
    }

    [Fact]
    public void TheProductCurveReachesAPositionThatHasNone()
    {
        var rows = new[] { Row("CDB-X", Start, 1000, "p1") };

        var bare = Position(rows);
        Assert.Null(bare.YieldCurve);
        Assert.Equal("missing_curve", bare.Pricing!.Reason);

        var priced = Position(rows, Product("p1", "CDB-X"));
        Assert.Equal(("pct_cdi", 110d), (priced.YieldCurve!.CurveType, priced.YieldCurve.RateValue));
        Assert.Null(priced.Pricing!.Reason);
        Assert.True(priced.BalanceBrl > 1000);

        // The name of the product decides nothing: any issuer, any of the curves.
        var fixedRate = Position([Row("LF-Y", Start, 1000, "p2")], Product("p2", "LF-Y", "prefixado", 12));
        Assert.Equal("prefixado", fixedRate.YieldCurve!.CurveType);
        Assert.Null(fixedRate.Pricing!.Reason);
        Assert.InRange(fixedRate.BalanceBrl, 1090, 1115);
    }

    [Fact]
    public void TheRowsOwnCurveWinsAndAStrayContractIsIgnored()
    {
        var own = new YieldCurveConfig("pct_cdi", 95);
        var stated = Position([Row("CDB-X", Start, 1000, "p1", own)], Product("p1", "CDB-X"));
        Assert.Equal(95, stated.YieldCurve!.RateValue);
        Assert.Equal(Position([Row("CDB-X", Start, 1000, "p1", own)]).BalanceBrl, stated.BalanceBrl);

        var rows = new[] { Row("CDB-X", Start, 1000, "p1") };
        // Registered under another ticker, held by another owner, repeated, or with terms the engine does not accept.
        Assert.Null(Position(rows, Product("p1", "CDB-Z")).YieldCurve);
        Assert.Null(Position(rows, Product("p1", "CDB-X", owner: "other")).YieldCurve);
        Assert.Null(Position(rows, Product("p1", "CDB-X"), Product("p1", "CDB-X", rate: 120)).YieldCurve);
        Assert.Null(Position(rows, Product("p1", "CDB-X", "selic_plus")).YieldCurve);
        Assert.Null(Position(rows, Product("p9", "CDB-X")).YieldCurve);
    }

    [Fact]
    public void TaxFollowsTheContractAndOtherwiseTheNameAsBefore()
    {
        var curve = new YieldCurveConfig("pct_cdi", 110);
        PortfolioAsset Held(string ticker, CustomProduct? product = null, DateOnly? since = null) =>
            Position([Row(ticker, since ?? Start, 1000, product?.Id, curve)], product is null ? [] : [product]);

        // Nothing in the name says exempt or taxed. The contract does.
        var taxed = Held("LC-X");
        Assert.True(taxed.EstimatedIrBrl > 0);
        var exempt = Held("LC-X", Product("p", "LC-X", regime: "Isento"));
        Assert.Equal(0, exempt.EstimatedIrBrl);
        Assert.Equal(exempt.BalanceBrl, exempt.NetBalanceBrl);
        Assert.Equal(taxed.BalanceBrl, exempt.BalanceBrl);

        // The name says exempt and the contract says otherwise.
        Assert.Equal(0, Held("LCI-X").EstimatedIrBrl);
        Assert.Equal(taxed.EstimatedIrBrl, Held("LCI-X", Product("p", "LCI-X", regime: "regressivo")).EstimatedIrBrl);

        // A silent contract, or a regime in words the engine does not know, changes nothing.
        foreach (var ticker in new[] { "LC-X", "LCI-X", "CDB-X", "RDB-X" })
            foreach (var regime in new[] { null, "IR", "" })
            {
                var before = Held(ticker);
                var after = Held(ticker, Product("p", ticker, regime: regime));
                Assert.Equal((before.BalanceBrl, before.NetBalanceBrl, before.EstimatedIrBrl, before.EstimatedIrRatePct),
                    (after.BalanceBrl, after.NetBalanceBrl, after.EstimatedIrBrl, after.EstimatedIrRatePct));
            }

        // IOF only bites in the first thirty days.
        var recent = Today.AddDays(-10);
        var byName = Held("CDB-X", since: recent);
        var none = Held("LC-X", since: recent);
        Assert.True(byName.NetBalanceBrl < none.NetBalanceBrl);
        Assert.Equal(byName.NetBalanceBrl, Held("LC-X", Product("p", "LC-X", iof: true), recent).NetBalanceBrl);
        Assert.Equal(none.NetBalanceBrl, Held("CDB-X", Product("p", "CDB-X", iof: false), recent).NetBalanceBrl);
        Assert.Equal(byName.NetBalanceBrl, Held("CDB-X", Product("p", "CDB-X", regime: "regressivo"), recent).NetBalanceBrl);
        // Exempt by contract and silent about IOF: none.
        var free = Held("CDB-X", Product("p", "CDB-X", regime: "isento"), recent);
        Assert.Equal(free.BalanceBrl, free.NetBalanceBrl);
    }

    static double? ClassTwr(params (string Ticker, YieldCurveConfig Curve, (DateOnly Day, double Amount)[] Deposits)[] held)
    {
        var rows = held.SelectMany(h => h.Deposits.Select((d, i) => Row(h.Ticker, d.Day, d.Amount, curve: h.Curve, id: $"-{i}"))).ToList();
        var context = new ConsolidationMarketContext(AsOfDate: Today, HistoricalDailyCdiPct: Cdi);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, context);
        return PortfolioProfitabilityEngine.ComputeFixedIncomeClassTwrPct(assets, rows, Today, context);
    }

    static double Own(YieldCurveConfig curve, params (DateOnly Day, double Amount)[] deposits) =>
        FixedIncomeYieldEngine.ComputeDetailedAccrual(deposits.Select((d, i) => Row("X", d.Day, d.Amount, curve: curve, id: $"-{i}")).ToList(),
            curve, Today, historicalDailyCdiPct: Cdi).TwrProfitabilityPct;

    [Fact]
    public void TheClassReturnUsesEachPositionsOwnCurve()
    {
        var cdi = new YieldCurveConfig("pct_cdi", 100);
        var fixedRate = new YieldCurveConfig("prefixado", 6);
        var mid = new DateOnly(2026, 6, 15);

        // Alone, a class is its only position, deposits included.
        Assert.Equal(Own(fixedRate, (Start, 1000)), ClassTwr(("LF-Y", fixedRate, [(Start, 1000)]))!.Value, 2);
        Assert.Equal(Own(fixedRate, (Start, 1000), (mid, 5000)),
            ClassTwr(("LF-Y", fixedRate, [(Start, 1000), (mid, 5000)]))!.Value, 1);

        // Six per cent a year is not six per cent of the CDI.
        var low = Own(fixedRate, (Start, 1000));
        var high = Own(cdi, (Start, 1000));
        Assert.True(high > low + 3);
        var mixed = ClassTwr(("RDB-A", cdi, [(Start, 1000)]), ("LF-Y", fixedRate, [(Start, 1000)]))!.Value;
        Assert.InRange(mixed, low + 1, high - 1);
        Assert.Equal((low + high) / 2, mixed, 0);

        // A late deposit into the slower one is not return, and pulls the class toward it only from then on.
        var late = ClassTwr(("RDB-A", cdi, [(Start, 1000)]), ("LF-Y", fixedRate, [(mid, 9000)]))!.Value;
        Assert.InRange(late, low, high);
    }

    [Fact]
    public void AClassThatOnlyFollowsTheCdiKeepsItsNumber()
    {
        var a = new YieldCurveConfig("pct_cdi", 100);
        var b = new YieldCurveConfig("pct_cdi", 120);
        var mid = new DateOnly(2026, 6, 15);
        var rows = new[] { Row("RDB-A", Start, 1000, curve: a), Row("RDB-B", mid, 3000, curve: b) }.ToList();
        var context = new ConsolidationMarketContext(AsOfDate: Today, HistoricalDailyCdiPct: Cdi);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(Time, Owner, rows, null, context);

        // The calculation as it was before this change.
        var total = assets.Sum(x => x.BalanceBrl);
        var blended = new YieldCurveConfig("pct_cdi", assets.Sum(x => x.BalanceBrl * x.YieldCurve!.RateValue) / total, "CDI");
        var before = FixedIncomeYieldEngine.ComputeDetailedAccrual(rows, blended, Today, context.CdiAnnualPct,
            context.IpcaAnnualPct, Cdi, null).TwrProfitabilityPct;

        Assert.Equal(before, PortfolioProfitabilityEngine.ComputeFixedIncomeClassTwrPct(assets, rows, Today, context));
    }

    [Fact]
    public async Task ContractsTravelWithTheBookButNeverCreateAMarketContext()
    {
        var empty = await new PortfolioUseCasesTests.FakePortfolioRepository().ReadCompleteAsync(Owner, default);
        var book = empty with { CustomProducts = [Product("p1", "CDB-X"), Product("p2", "CDB-Y", owner: "other")] };

        Assert.Null(PlanQuoteBook.Attach(book, [], null));
        var attached = PlanQuoteBook.Attach(book, [], new ConsolidationMarketContext())!;
        Assert.Equal("p1", Assert.Single(attached.Products!).Id);
        Assert.Null(PlanQuoteBook.Attach(empty, [], new ConsolidationMarketContext())!.Products);
    }

    [Fact]
    public void ANewProductMayStateItsIofAndAnOldRequestStillSignsTheSame()
    {
        var plain = new CreateCustomProduct("p1", "CDB-X", "CDB X", "CDB", "Banco", "pct_cdi", 110);
        Assert.True(plain.IsValid());
        Assert.True((plain with { Iof = false, TaxRegime = "isento" }).IsValid());
        Assert.DoesNotContain("iof", System.Text.Json.JsonSerializer.Serialize(plain), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"Iof\":true", System.Text.Json.JsonSerializer.Serialize(plain with { Iof = true }));
    }
}
