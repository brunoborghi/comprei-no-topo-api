using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class PlanLedgerTests
{
    const string Uid = "synthetic", Shared = "2026-05-31";
    static MemoryStream Pdf => new([37, 80, 68, 70, 45]);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task StatementAndSwapAreAtomicOnOneDocumentPerRow() => Check(false);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task StatementAndSwapAreAtomicOnDailyBlocks() => Check(true);

    static async Task Check(bool blocks)
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-swap-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var layout = blocks ? new DailyBlocks() : null;
        var repo = new FirestorePortfolioRepository(db, blocks: layout, reuseCommandReads: blocks);
        var user = db.Collection("users").Document(Uid);
        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo);

        // Other assets share a day with the first contribution, in more than one block.
        if (layout != null) await layout.SeedAsync(user, 40, n => n < 20 ? Shared : "2026-06-10", ct);
        else
            for (var n = 0; n < 3; n++)
                Assert.True((await new AddTransactionUseCase(repo, repo, repo).ExecuteAsync(Uid,
                    new AddTransactionRequest(Shared, "Negociação", "Compra", "TEST3", "Ações BR", 1, 10 + n, 10 + n), ct)).Ok);
        await reconcile.ExecuteAsync(Uid, ct);
        var before = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();

        var import = new ImportStatementUseCase(repo, repo, repo,
            new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks())), IfmStatementTests.Sources);
        PortfolioAttempt Attempt(string id, long revision) =>
            PortfolioAttempt.Create(id, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(null, Pdf), revision);
        var result = await import.ExecuteAsync(Uid, Pdf, null, Attempt("statement", before.Coverage!.Revision), ct);
        Assert.True(result.Ok);
        Assert.True(result.Imported > 0 && result.Quotes > 0);

        var imported = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(before.Coverage.Revision + 1, imported.Coverage!.Revision);
        Assert.Equal(before.Transactions.Count + result.Imported, imported.Transactions.Count);
        Assert.Equal(result.Quotes, imported.PlanQuotes.Count);
        var plan = imported.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.Equal("plan_quote", plan.Pricing!.Method);
        Assert.InRange((decimal)plan.BalanceBrl - result.Preview.BalanceBrl, -0.02m, 0.02m);
        Assert.Equal(imported.Coverage.Revision, (await repo.FindOperationAsync(Uid, "statement", ct))!.Revision);
        await Assert.ThrowsAsync<OperationReplayException>(() =>
            import.ExecuteAsync(Uid, Pdf, null, Attempt("statement", before.Coverage.Revision), ct));

        // Swap: rows leave and enter the shared day together, and one enters a new day.
        var others = imported.Transactions.Where(t => t.Ticker == "TEST3" && t.Date == Shared).OrderBy(t => t.Id).ToList();
        var removals = new[] { others[0].Id, others[^1].Id, others[others.Count / 2].Id }.Distinct().ToList();
        PortfolioTransaction Row(string id, string date) =>
            new(id, Uid, date, "Negociação", "Compra", "TEST3", "Ações BR", 2, 10, 20, 0, "Confirmado", "");
        var additions = new[] { Row("swap-a", Shared), Row("swap-b", Shared), Row("swap-c", "2026-06-15") };
        var (assets, summary, receipt) = Publication(imported, removals, additions, "swap");
        await repo.ReplaceAsync(imported, new(removals, additions, []), assets, summary, receipt, ct);

        var swapped = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(imported.Transactions.Select(t => t.Id).Except(removals).Concat(additions.Select(t => t.Id)).Order(),
            swapped.Transactions.Select(t => t.Id).Order());
        Assert.Equal(imported.Transactions.Where(t => !removals.Contains(t.Id)).OrderBy(t => t.Id),
            swapped.Transactions.Where(t => !t.Id.StartsWith("swap-", StringComparison.Ordinal)).OrderBy(t => t.Id));
        Assert.Equal(plan.BalanceBrl, swapped.Assets.Single(a => a.Ticker == plan.Ticker).BalanceBrl);
        Assert.Equal(result.Quotes, swapped.PlanQuotes.Count);

        // Refused swaps leave the revision where it was.
        var known = swapped.PlanQuotes[0];
        var (a2, s2, r2) = Publication(swapped, [], [], "quote");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReplaceAsync(swapped,
            new([], [], [known with { Quote = known.Quote + 0.0001m }]), a2, s2, r2, ct));
        var (a3, s3, r3) = Publication(swapped, [], [Row("swap-d", Shared)], "missing");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReplaceAsync(swapped,
            new(["absent"], [Row("swap-d", Shared)], []), a3, s3, r3, ct));
        var (a4, s4, r4) = Publication(swapped, [], [Row("swap-a", Shared)], "repeated");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReplaceAsync(swapped,
            new([], [Row("swap-a", Shared)], []), a4, s4, r4, ct));
        var (a5, s5, r5) = Publication(imported, [], [Row("swap-e", Shared)], "stale");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReplaceAsync(imported,
            new([], [Row("swap-e", Shared)], []), a5, s5, r5, ct));
        // An ordinary command cannot carry the statement's receipt, nor the swap an ordinary one.
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.CommitAsync(swapped, [], null, a2, s2, ct, r2));

        await reconcile.ExecuteAsync(Uid, ct);
        var final = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(swapped.Coverage!.Revision + 1, final.Coverage!.Revision);
        Assert.Equal(swapped.Transactions.Count, final.Transactions.Count);
        Assert.Equal("plan_quote", final.Assets.Single(a => a.Ticker == plan.Ticker).Pricing!.Method);
    }

    static (List<PortfolioAsset>, PortfolioConsolidatedSummary, OperationReceipt) Publication(PortfolioSnapshot basis,
        IReadOnlyList<string> removals, IReadOnlyList<PortfolioTransaction> additions, string id)
    {
        var now = DateTimeOffset.UtcNow;
        var time = new ConsolidationTime(now, DateOnly.FromDateTime(now.UtcDateTime));
        var all = basis.Transactions.Where(t => !removals.Contains(t.Id)).Concat(additions).ToList();
        var context = PlanQuoteBook.Attach(basis, all, null);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, Uid, all,
            basis.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time, all, assets, marketContext: context);
        var revision = basis.Coverage!.Revision;
        var receipt = PortfolioAttempt.Create(id, ImportStatementUseCase.Action, id, revision)
            .Confirm("ifm:test:" + id, revision + 1, assets.Count);
        return (assets, summary, receipt);
    }
}
