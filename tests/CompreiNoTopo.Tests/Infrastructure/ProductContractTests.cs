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

        var stored = (await db.Collection($"users/{uid}/customProducts").GetSnapshotAsync(ct)).ToDictionary(d => d.Id);
        Assert.False(stored["lf-1"].GetValue<bool>("iof"));
        Assert.False(stored["lf-2"].ContainsField("iof"));
        var products = (await repo.ReadCompleteAsync(uid, ct)).CustomProducts.ToDictionary(p => p.Id);
        Assert.Equal(("isento", (bool?)false), (products["lf-1"].TaxRegime, products["lf-1"].Iof));
        Assert.Null(products["lf-2"].Iof);

        var add = new AddTransactionUseCase(repo, repo, repo, clock: clock);
        foreach (var (ticker, product) in new[] { ("LF-A", "lf-1"), ("LF-B", "lf-2") })
        {
            var (ok, error, _) = await add.ExecuteAsync(uid, new AddTransactionRequest("2026-01-05", "Negociação", "Compra",
                ticker, "Renda Fixa", null, null, 1000, CustomProductId: product), ct);
            Assert.True(ok, error);
        }

        var book = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal("current", book.Coverage!.Status);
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

        // A later recalculation keeps the contract terms.
        await new ReconcilePortfolioUseCase(repo, repo, repo, clock: clock).ExecuteAsync(uid, ct);
        var again = (await repo.ReadCompleteAsync(uid, ct)).Assets.ToDictionary(a => a.Ticker);
        Assert.Equal((exempt.BalanceBrl, exempt.NetBalanceBrl), (again["LF-A"].BalanceBrl, again["LF-A"].NetBalanceBrl));
        Assert.Equal((taxed.BalanceBrl, taxed.NetBalanceBrl), (again["LF-B"].BalanceBrl, again["LF-B"].NetBalanceBrl));
    }
}
