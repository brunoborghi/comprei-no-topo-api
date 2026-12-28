using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

// Every path that recalculates a book kept in plan units must value it by the stored quote.
public class PlanQuoteBookTests
{
    const string Uid = "u";
    const string Plan = "PREV-X";
    static readonly DateOnly January = new(2026, 1, 31), February = new(2026, 2, 28);

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 10, 15, 0, 0, TimeSpan.Zero);
    }

    static PortfolioTransaction Contribution => new("p1", Uid, "2026-01-31", "Fluxo externo", "Aporte", Plan,
        "Previdência / Outros", 100, 10, 1000, 0, "Confirmado", "", ExternalId: "ifm:1:2026-01:PREV-X:participante");
    static PortfolioTransaction Stock => new("s1", Uid, "2026-01-10", "Negociação", "Compra", "ABCD3", "Ações BR",
        10, 10, 100, 0, "Confirmado", "");
    static AddTransactionRequest Other => new("2026-02-10", "Negociação", "Compra", "WXYZ3", "Ações BR", 5, 20, 100);

    static PortfolioUseCasesTests.FakePortfolioRepository Book()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Transactions.AddRange([Contribution, Stock]);
        repo.PlanQuotes.AddRange([new(Uid, Plan, January, 10m), new(Uid, Plan, February, 12m)]);
        return repo;
    }

    static void AssertQuoted(IEnumerable<PortfolioAsset> assets)
    {
        var plan = assets.Single(a => a.Ticker == Plan);
        Assert.Equal(1200, plan.BalanceBrl);
        Assert.Equal("plan_quote", plan.Pricing!.Method);
        Assert.Equal("2026-02-28", plan.Pricing.AsOf);
    }

    [Fact]
    public async Task ReconcileValuesThePlanByItsQuote()
    {
        var repo = Book();
        await new ReconcilePortfolioUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, default);
        AssertQuoted(repo.Assets);
    }

    [Fact]
    public async Task AddingAnotherAssetKeepsThePlanQuoted()
    {
        var repo = Book();
        var (ok, error, _) = await new AddTransactionUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, Other, default);
        Assert.True(ok, error);
        AssertQuoted(repo.Assets);
    }

    [Fact]
    public async Task DeletingAnotherAssetKeepsThePlanQuoted()
    {
        var repo = Book();
        await new DeleteTransactionUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, "s1", default);
        AssertQuoted(repo.Assets);
    }

    [Fact]
    public async Task ImportsKeepThePlanQuoted()
    {
        var repo = Book();
        var (ok, error, _) = await new ImportPortfolioUseCase(repo, repo, repo, clock: new Clock())
            .ExecuteAsync(Uid, new([Other]), default);
        Assert.True(ok, error);
        AssertQuoted(repo.Assets);

        repo = Book();
        await new ImportBatchUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, "batch",
            new(1, 1, 0, repo.Revision, [new(1, "distinct", Other)]), default);
        AssertQuoted(repo.Assets);
    }

    [Fact]
    public async Task ReadWithoutAProjectionValuesThePlanByItsQuote()
    {
        var repo = Book();
        repo.CoverageOverride = new(0, null, 2, 0, 0, true, "legacy") { ReadToken = "fake" };
        var read = await new GetPortfolioUseCase(repo, clock: new Clock()).ExecuteAsync(Uid, default);
        AssertQuoted(read.Assets);
    }

    [Fact]
    public async Task ChangingAnotherValuationKeepsThePlanReturnsOnTheQuote()
    {
        var repo = Book();
        repo.Transactions[1] = new("c1", Uid, "2026-01-10", "Negociação", "Compra", "CDB-A", "Renda Fixa", 10, 100, 1000, 0,
            "Confirmado", "", YieldCurve: new("pct_cdi", 100));
        await new ReconcilePortfolioUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, default);
        var result = await new UpdateAssetValuationUseCase(repo, repo, repo, clock: new Clock())
            .ExecuteAsync(Uid, "CDB-A", new(ManualBalanceBrl: 1100), default);
        Assert.True(result.Ok, result.Error);
        AssertQuoted(repo.Assets);
        Assert.Contains(repo.Summary!.Returns!.Instruments.Single(s => s.Key == Plan).Points, p => p.Input.Source == "plan_quote");
    }

    [Fact]
    public async Task LedgerEvidenceCarriesTheQuotes()
    {
        var book = new PortfolioSnapshot(Uid, [], [Contribution], [], [], [], [], "")
        { PlanQuotes = [new(Uid, Plan, January, 10m)] };
        var context = await new MarketEvidenceReader(new CompreiNoTopo.Tests.Infrastructure.InMemorySharedMarketRepository(), null!)
            .ReadMarketAsync(book, default);
        Assert.Equal(10m, context.PlanQuotes![(Plan, January)]);
    }

    [Fact]
    public async Task LedgerInRealsIgnoresTheQuotes()
    {
        var repo = Book();
        repo.Transactions[0] = Contribution with { Quantity = 1, UnitPrice = 1000 };
        await new ReconcilePortfolioUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, default);
        Assert.NotEqual("plan_quote", repo.Assets.Single(a => a.Ticker == Plan).Pricing!.Method);
    }

    [Fact]
    public void AttachKeepsTheCallersContextAndRejectsForeignOrRepeatedQuotes()
    {
        PortfolioSnapshot Snapshot(params PlanQuote[] quotes) =>
            new(Uid, [], [Contribution], [], [], [], [], "") { PlanQuotes = quotes };

        Assert.Null(PlanQuoteBook.Attach(Snapshot(), [Contribution], null));
        var context = new ConsolidationMarketContext(CdiAnnualPct: 10);
        var attached = PlanQuoteBook.Attach(Snapshot(new PlanQuote(Uid, Plan, January, 10m)), [Contribution], context)!;
        Assert.Equal(10, attached.CdiAnnualPct);
        Assert.Equal(10m, attached.PlanQuotes![(Plan, January)]);

        Assert.Throws<PortfolioConflictException>(() =>
            PlanQuoteBook.Attach(Snapshot(new PlanQuote("other", Plan, January, 10m)), [Contribution], null));
        Assert.Throws<PortfolioConflictException>(() => PlanQuoteBook.Attach(
            Snapshot(new PlanQuote(Uid, Plan, January, 10m), new PlanQuote(Uid, "prev-x", January, 11m)), [Contribution], null));
        Assert.Throws<PortfolioConflictException>(() =>
            Snapshot(new PlanQuote("other", Plan, January, 10m)).RequireComplete(Uid));
    }

    [Fact]
    public void StoredDocumentMapsToQuotesAndAnInvalidOneIsRejected()
    {
        Dictionary<string, object> Doc(object quotes, string owner = Uid, string ticker = Plan) =>
            new() { ["ownerId"] = owner, ["ticker"] = ticker, ["quotes"] = quotes };
        var id = FirestorePortfolioRepository.PlanQuoteId(Plan);

        var quotes = FirestorePortfolioRepository.MapPlanQuotes(id,
            Doc(new Dictionary<string, object> { ["2026-01-31"] = "10.0000", ["2026-02-28"] = "48.4770" }), Uid);
        Assert.Equal([new(Uid, Plan, January, 10m), new(Uid, Plan, February, 48.4770m)], quotes.OrderBy(q => q.Day));

        foreach (var bad in new[]
        {
            Doc(new Dictionary<string, object> { ["2026-01-31"] = "10" }, owner: "other"),
            Doc(new Dictionary<string, object> { ["2026-01-31"] = "10" }, ticker: "prev-x"),
            Doc(new Dictionary<string, object> { ["2026-01-31"] = 10.0 }),
            Doc(new Dictionary<string, object> { ["2026-01-31"] = "0" }),
            Doc(new Dictionary<string, object> { ["31/01/2026"] = "10" }),
            Doc(new Dictionary<string, object>()),
            Doc("10")
        })
            Assert.Throws<PortfolioConflictException>(() => FirestorePortfolioRepository.MapPlanQuotes(id, bad, Uid));
        Assert.Throws<PortfolioConflictException>(() => FirestorePortfolioRepository.MapPlanQuotes("other",
            Doc(new Dictionary<string, object> { ["2026-01-31"] = "10" }), Uid));
    }
}
