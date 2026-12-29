using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A plan entered in reais for years is swapped for rows in plan units, with its copy, and swapped back.
public class PlanMigrationTests
{
    const string Uid = "synthetic", Old = "PREV-IFM-B3", Class = "Previdência / Outros";
    static readonly DateOnly First = new(2020, 9, 1), Last = new(2026, 11, 1);
    static MemoryStream Pdf => new([37, 80, 68, 70, 45]);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task MigrationAndRevertAreAtomicOnOneDocumentPerRow() => Check(false);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task MigrationAndRevertAreAtomicOnDailyBlocks() => Check(true);

    // One profile, 500 from each origin a month, from 09/2020 to 11/2026: 75 months, 150 contributions.
    internal static List<StatementBlock> Statement()
    {
        var blocks = new List<StatementBlock>();
        decimal balance = 0, quote = 0;
        for (var month = First; month <= Last; month = month.AddMonths(1))
        {
            var next = quote == 0 ? 20.0000m : decimal.Round(quote * 1.0071m, 4);
            var pct = quote == 0 ? 0 : decimal.Round((next / quote - 1) * 100, 2);
            var yield = quote == 0 ? 0 : decimal.Round(balance * (next / quote - 1), 2);
            balance += 500 + yield;
            blocks.Add(new(month, "B3 Agressivo", next, pct, new(500, yield, balance), new(500, yield, balance),
                new(1000, 2 * yield, 2 * balance)));
            quote = next;
        }
        return blocks;
    }

    static async Task Check(bool blocks)
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-migrate-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var layout = blocks ? new DailyBlocks() : null;
        var repo = new FirestorePortfolioRepository(db, blocks: layout, reuseCommandReads: blocks);
        var user = db.Collection("users").Document(Uid);

        // Other assets share days with the plan. The plan has one row a month and one after the statement.
        if (layout != null) await layout.SeedAsync(user, 40, n => n < 20 ? "2021-03-15" : "2026-06-15", ct);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(Uid, ct);
        var legacy = new List<AddTransactionRequest>
        {
            new("2021-03-15", "Negociação", "Compra", "TEST3", "Ações BR", 3, 10, 30, ExternalId: "inv10:stock")
        };
        for (var month = First; month <= Last.AddMonths(1); month = month.AddMonths(1))
            legacy.Add(new($"{month:yyyy-MM}-15", "Negociação", "Compra", Old, Class, 1, 1000, 1000, ExternalId: $"inv10:{month:yyyy-MM}"));
        Assert.True((await new ImportPortfolioUseCase(repo, repo, repo).ExecuteAsync(Uid, new(legacy), ct)).Ok);
        var before = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        var others = before.Assets.Where(a => a.Ticker != Old).OrderBy(a => a.Ticker).Select(a => (a.Ticker, a.Quantity, a.BalanceBrl)).ToList();

        var import = new ImportStatementUseCase(repo, repo, repo,
            new IfmStatementTests.Reader(IfmStatementTests.Words(Statement())), IfmStatementTests.Sources);
        PortfolioAttempt Attempt(string id, long revision, bool migrate = true) =>
            PortfolioAttempt.Create(id, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(null, Pdf, migrate), revision);
        var refused = await import.ExecuteAsync(Uid, Pdf, null, Attempt("append", before.Coverage!.Revision, false), ct);
        Assert.Contains(refused.Preview.Issues, i => i.Code == "legacy_rows");

        var result = await import.ExecuteAsync(Uid, Pdf, null, Attempt("migrate", before.Coverage.Revision), ct, migrate: true);
        Assert.True(result.Ok, string.Join("; ", result.Preview.Issues.Select(i => $"{i.Month} {i.Code}")));
        Assert.Equal((76, 151, 75), (result.Removed, result.Imported, result.Quotes));

        var migrated = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(before.Coverage.Revision + 1, migrated.Coverage!.Revision);
        Assert.Equal(before.Transactions.Count - 76 + 151, migrated.Transactions.Count);
        Assert.DoesNotContain(migrated.Transactions, t => t.ExternalId?.StartsWith("inv10:20", StringComparison.Ordinal) == true);
        Assert.Equal(before.Transactions.Where(t => t.Ticker != Old).OrderBy(t => t.Id),
            migrated.Transactions.Where(t => t.Ticker == "TEST3" || t.ExternalId == null).OrderBy(t => t.Id));
        Assert.Equal(others, migrated.Assets.Where(a => a.Ticker == "TEST3" || !a.Ticker.StartsWith("PREV", StringComparison.Ordinal))
            .OrderBy(a => a.Ticker).Select(a => (a.Ticker, a.Quantity, a.BalanceBrl)));
        var plan = migrated.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.Equal("plan_quote", plan.Pricing!.Method);
        // Units times quote against a balance built from 75 monthly yields rounded to the cent.
        // Ten cents is the acceptance limit of the migration.
        Assert.InRange((decimal)plan.BalanceBrl - result.Preview.BalanceBrl - 1000, -0.10m, 0.10m);
        Assert.Equal(migrated.Coverage.Revision, (await repo.FindOperationAsync(Uid, "migrate", ct))!.Revision);

        // The copy: this owner's, by the operation, exactly the rows that left.
        var archive = (await repo.ReadArchiveAsync(Uid, "migrate", ct))!;
        Assert.Equal(before.Transactions.Where(t => t.Ticker == Old).OrderBy(t => t.Id), archive.Rows.OrderBy(t => t.Id));
        Assert.Null(await repo.ReadArchiveAsync("someone-else", "migrate", ct));
        Assert.Null(await repo.ReadArchiveAsync(Uid, "append", ct));
        Assert.Null(await repo.ReadArchiveAsync(Uid, "../migrate", ct));
        // It is outside the audited book: reading it back did not move the revision or the reading.
        Assert.Equal(migrated.Coverage.Revision, (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent().Coverage!.Revision);

        // A lost response is answered by the receipt, and the copy is not written twice.
        await Assert.ThrowsAsync<OperationReplayException>(() =>
            import.ExecuteAsync(Uid, Pdf, null, Attempt("migrate", before.Coverage.Revision), ct, migrate: true));

        // Reais cannot come back by another route while the ticker is in quotas.
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new AddTransactionUseCase(repo, repo, repo).ExecuteAsync(Uid,
            new("2026-12-20", "Negociação", "Compra", plan.Ticker, Class, 1, 1000, 1000), ct));

        PortfolioAttempt Undo(string id, long revision) =>
            PortfolioAttempt.Create(id, ImportStatementUseCase.RevertAction, "migrate", revision);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => import.RevertAsync(Uid, "migrate", Undo("stale", before.Coverage.Revision), ct));
        var reverted = await import.RevertAsync(Uid, "migrate", Undo("revert", migrated.Coverage.Revision), ct);
        Assert.True(reverted.Ok);
        Assert.Equal((76, 151), (reverted.Restored, reverted.Removed));

        var after = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(migrated.Coverage.Revision + 1, after.Coverage!.Revision);
        Assert.Equal(before.Transactions.OrderBy(t => t.Id), after.Transactions.OrderBy(t => t.Id));
        Assert.Equal(75, after.PlanQuotes.Count);
        var old = after.Assets.Single(a => a.Ticker == Old);
        Assert.NotEqual("plan_quote", old.Pricing?.Method);
        Assert.Equal(before.Assets.Single(a => a.Ticker == Old).BalanceBrl, old.BalanceBrl);
        Assert.Equal(others, after.Assets.Where(a => !a.Ticker.StartsWith("PREV", StringComparison.Ordinal))
            .OrderBy(a => a.Ticker).Select(a => (a.Ticker, a.Quantity, a.BalanceBrl)));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => import.RevertAsync(Uid, "migrate", Undo("twice", after.Coverage.Revision), ct));
    }
}
