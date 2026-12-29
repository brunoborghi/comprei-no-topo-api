using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class ProductContractTests
{
    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheStoredContractPricesAPositionEnteredWithoutACurve()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-contract-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        const string uid = "synthetic";
        var repo = new FirestorePortfolioRepository(db);
        var clock = new Clock();
        var create = new CreateProductHandler(repo, repo, repo, clock);
        async Task<long> Revision() => (await repo.ReadCompleteAsync(uid, ct)).Coverage!.Revision;
        async Task Register(CreateCustomProduct product) => await create.ExecuteAsync(uid, product,
            PortfolioAttempt.Create("new-" + product.Id, CreateProductHandler.Action, product, await Revision()), ct);

        // Neither name carries a hint of the tax treatment. Only one states its IOF.
        await Register(new("lf-1", "LF-A", "Letra A", "Letra financeira", "Banco A", "prefixado", 12, "isento", null, false));
        await Register(new("lf-2", "LF-B", "Letra B", "Letra financeira", "Banco B", "prefixado", 12));

        // A bond that pays interest along the way and has a date to end.
        await Register(new("deb-1", "DEB-C", "Debênture C", "Debênture", "Emissor C", "prefixado", 12,
            Maturity: "2031-03-15", Liquidity: "vencimento", Payments: "juros_periodicos"));

        var stored = (await db.Collection($"users/{uid}/customProducts").GetSnapshotAsync(ct)).ToDictionary(d => d.Id);
        Assert.False(stored["lf-1"].GetValue<bool>("iof"));
        Assert.False(stored["lf-2"].ContainsField("iof"));
        var products = (await repo.ReadCompleteAsync(uid, ct)).CustomProducts.ToDictionary(p => p.Id);
        Assert.Equal(("isento", (bool?)false), (products["lf-1"].TaxRegime, products["lf-1"].Iof));
        Assert.Null(products["lf-2"].Iof);
        Assert.All(new[] { "maturity", "liquidity", "payments" }, field => Assert.False(stored["lf-2"].ContainsField(field)));
        Assert.Equal(("2031-03-15", "vencimento", "juros_periodicos"),
            (products["deb-1"].Maturity, products["deb-1"].Liquidity, products["deb-1"].Payments));
        Assert.Equal((null, null, null), (products["lf-2"].Maturity, products["lf-2"].Liquidity, products["lf-2"].Payments));

        var add = new AddTransactionUseCase(repo, repo, repo, clock: clock);
        foreach (var (ticker, product) in new[] { ("LF-A", "lf-1"), ("LF-B", "lf-2"), ("DEB-C", "deb-1") })
        {
            var (ok, error, _) = await add.ExecuteAsync(uid, new AddTransactionRequest("2026-01-05", "Negociação", "Compra",
                ticker, "Renda Fixa", null, null, 1000, CustomProductId: product), ct);
            Assert.True(ok, error);
        }

        var (paid, refusal, _) = await add.ExecuteAsync(uid, new AddTransactionRequest("2026-06-15", "Renda", "Rendimento",
            "DEB-C", "Renda Fixa", null, null, 50), ct);
        Assert.True(paid, refusal);

        // Principal comes back only where the contract says it does, and only in fixed income.
        async Task<(bool Ok, string? Error)> Amortize(string ticker, string cls = "Renda Fixa")
        {
            try
            {
                var (done, why, _) = await add.ExecuteAsync(uid, new AddTransactionRequest("2026-07-15", "", "Amortização",
                    ticker, cls, null, null, 100), ct);
                return (done, why);
            }
            catch (PortfolioConflictException e) { return (false, e.Message); }
        }
        Assert.False((await Amortize("DEB-C")).Ok);
        Assert.False((await Amortize("LF-B")).Ok);
        Assert.False((await Amortize("DEB-D", "Ações BR")).Ok);
        await Register(new("deb-2", "DEB-D", "Debênture D", "Debênture", "Emissor D", "prefixado", 12, Payments: "amortizacao"));
        Assert.False((await Amortize("DEB-D")).Ok);
        var (bought, _, _) = await add.ExecuteAsync(uid, new AddTransactionRequest("2026-01-05", "Negociação", "Compra",
            "DEB-D", "Renda Fixa", null, null, 1000, CustomProductId: "deb-2"), ct);
        Assert.True(bought);
        var amortization = await Amortize("DEB-D");
        Assert.True(amortization.Ok, amortization.Error);

        var book = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal("current", book.Coverage!.Status);
        var amortized = book.Assets.Single(a => a.Ticker == "DEB-D");
        Assert.Equal(900, amortized.InvestedBrl);
        // The estimate of what each contract paid survives the round trip to the store.
        var returned = Assert.Single(amortized.FixedIncome!.Payments!);
        Assert.Equal((100d, 100d, 0d), (returned.PaidBrl, returned.PrincipalBrl, returned.EstimatedIrBrl));
        var coupon = Assert.Single(book.Assets.Single(a => a.Ticker == "DEB-C").FixedIncome!.Payments!);
        Assert.Equal((50d, 0d, 22.5, 11.25), (coupon.PaidBrl, coupon.PrincipalBrl, coupon.EstimatedIrRatePct, coupon.EstimatedIrBrl));
        Assert.Null(book.Assets.Single(a => a.Ticker == "LF-A").FixedIncome!.Payments);
        Assert.Equal("Evento corporativo", book.Transactions.Single(t => t.Type == "Amortização").Group);
        var exempt = book.Assets.Single(a => a.Ticker == "LF-A");
        var taxed = book.Assets.Single(a => a.Ticker == "LF-B");
        Assert.All(new[] { exempt, taxed }, a =>
        {
            Assert.Equal(("prefixado", 12d), (a.YieldCurve!.CurveType, a.YieldCurve.RateValue));
            Assert.Null(a.Pricing!.Reason);
            Assert.True(a.BalanceBrl > 1090);
        });
        Assert.Equal(exempt.BalanceBrl, taxed.BalanceBrl);
        Assert.Equal(exempt.BalanceBrl, exempt.NetBalanceBrl);
        Assert.True(taxed.NetBalanceBrl < taxed.BalanceBrl);

        // Same terms as LF-B, less the interest paid and what it would have earned since.
        var paying = book.Assets.Single(a => a.Ticker == "DEB-C");
        Assert.InRange(taxed.BalanceBrl - paying.BalanceBrl, 50.01, 54);
        Assert.InRange(taxed.BalanceBrl - amortized.BalanceBrl, 100.01, 106);
        Assert.Equal((null, "2031-03-15"), (paying.Pricing!.Reason, paying.Pricing.Maturity));
        Assert.Null(taxed.Pricing!.Maturity);

        // A later recalculation keeps the contract terms.
        await new ReconcilePortfolioUseCase(repo, repo, repo, clock: clock).ExecuteAsync(uid, ct);
        var again = (await repo.ReadCompleteAsync(uid, ct)).Assets.ToDictionary(a => a.Ticker);
        Assert.Equal((exempt.BalanceBrl, exempt.NetBalanceBrl), (again["LF-A"].BalanceBrl, again["LF-A"].NetBalanceBrl));
        Assert.Equal((taxed.BalanceBrl, taxed.NetBalanceBrl), (again["LF-B"].BalanceBrl, again["LF-B"].NetBalanceBrl));
        Assert.Equal((paying.BalanceBrl, "2031-03-15"), (again["DEB-C"].BalanceBrl, again["DEB-C"].Pricing!.Maturity));
        Assert.Equal((amortized.BalanceBrl, 900d), (again["DEB-D"].BalanceBrl, again["DEB-D"].InvestedBrl));
    }
}
