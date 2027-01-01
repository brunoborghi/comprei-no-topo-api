using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A reset takes the plan quotes and the migration copy with the book, and a restore brings them back.
public class PlanResetTests
{
    const string Uid = "synthetic", Old = "PREV-IFM-B3", Class = "Previdência / Outros";
    static MemoryStream Pdf => new([37, 80, 68, 70, 45]);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task ResetAndRestoreCarryThePlanOnOneDocumentPerRow() => Check(false);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task ResetAndRestoreCarryThePlanOnDailyBlocks() => Check(true);

    sealed record Seeded(FirestoreDb Db, FirestorePortfolioRepository Repo, DocumentReference User,
        ImportStatementUseCase Import, PortfolioSnapshot Before);

    static async Task<Seeded> Seed(bool blocks, string notes, bool plan, CancellationToken ct)
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-planreset-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var layout = blocks ? new DailyBlocks() : null;
        var repo = new FirestorePortfolioRepository(db, () => 14, blocks: layout, reuseCommandReads: blocks);
        var user = db.Collection("users").Document(Uid);
        if (layout != null) await layout.SeedAsync(user, 40, n => n < 20 ? "2021-03-15" : "2026-06-15", ct);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(Uid, ct);
        var legacy = new List<AddTransactionRequest>
        {
            new("2021-03-15", "Negociação", "Compra", "TEST3", "Ações BR", 3, 10, 30, ExternalId: "inv10:stock")
        };
        if (plan)
            for (var month = new DateOnly(2020, 9, 1); month <= new DateOnly(2026, 12, 1); month = month.AddMonths(1))
                legacy.Add(new($"{month:yyyy-MM}-15", "Negociação", "Compra", Old, Class, 1, 1000, 1000,
                    Notes: notes, ExternalId: $"inv10:{month:yyyy-MM}"));
        Assert.True((await new ImportPortfolioUseCase(repo, repo, repo).ExecuteAsync(Uid, new(legacy), ct)).Ok);
        var import = new ImportStatementUseCase(repo, repo, repo,
            new IfmStatementTests.Reader(IfmStatementTests.Words(PlanMigrationTests.Statement())), IfmStatementTests.Sources);
        return new(db, repo, user, import, (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent());
    }

    static PortfolioAttempt Migrate(long revision) =>
        PortfolioAttempt.Create("migrate", ImportStatementUseCase.Action, ImportStatementUseCase.Intent(null, Pdf, true), revision);

    static async Task Check(bool blocks)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var (db, repo, user, import, before) = await Seed(blocks, "", true, ct);
        Assert.True((await import.ExecuteAsync(Uid, Pdf, null, Migrate(before.Coverage!.Revision), ct, migrate: true)).Ok);
        var migrated = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        var plan = migrated.Assets.Single(a => a.Pricing?.Method == "plan_quote");
        var copy = (await repo.ReadArchiveAsync(Uid, "migrate", ct))!;
        var state = user.Collection("consolidated").Document("revision");
        Assert.True((await state.GetSnapshotAsync(ct)).GetValue<bool>(FirestorePortfolioRepository.PlanQuotesFlag));

        var id = migrated.Coverage!.ResetPreview!;
        var reset = await new ResetPortfolioUseCase(repo, repo).ExecuteAsync(Uid, new("ZERAR"), ct, id, migrated.Coverage.Revision);
        Assert.True(reset.Ok);
        Assert.Equal((1, 1), (reset.Data!.DeletedCounts["planQuotes"], reset.Data.DeletedCounts["planMigrations"]));

        // Nothing of the plan is left behind, and the mark that makes every opening read quotes is gone.
        Assert.Empty((await user.Collection("planQuotes").GetSnapshotAsync(ct)).Documents);
        Assert.Empty((await user.Collection("planMigrations").GetSnapshotAsync(ct)).Documents);
        Assert.False((await state.GetSnapshotAsync(ct)).ContainsField(FirestorePortfolioRepository.PlanQuotesFlag));
        Assert.Null(await repo.ReadArchiveAsync(Uid, "migrate", ct));
        var cleared = await repo.ReadCompleteAsync(Uid, ct);
        Assert.Equal(id, cleared.Coverage!.RestoreId);
        Assert.Empty(cleared.PlanQuotes);
        Assert.Empty(cleared.Transactions);

        // A quote or a copy written after the reset is not overwritten by the restore.
        foreach (var group in new[] { "planQuotes", "planMigrations" })
        {
            var stray = user.Collection(group).Document("stray");
            await stray.SetAsync(new { ownerId = Uid }, cancellationToken: ct);
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.RestoreAsync(Uid, id, ct));
            // Refused before anything is written: the book is not left fenced halfway.
            Assert.Equal("cleared", (await repo.ResetStatusAsync(Uid, id, ct))!.Status);
            await stray.DeleteAsync(cancellationToken: ct);
        }

        Assert.Equal("restored", (await repo.RestoreAsync(Uid, id, ct)).Status);
        var restored = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(migrated.Coverage.Revision + 2, restored.Coverage!.Revision);
        Assert.Equal(migrated.Transactions.OrderBy(t => t.Id), restored.Transactions.OrderBy(t => t.Id));
        Assert.Equal(migrated.PlanQuotes.OrderBy(q => q.Day), restored.PlanQuotes.OrderBy(q => q.Day));
        Assert.Equal(75, restored.PlanQuotes.Count);
        var back = restored.Assets.Single(a => a.Ticker == plan.Ticker);
        Assert.Equal(("plan_quote", plan.Quantity, plan.BalanceBrl), (back.Pricing!.Method, back.Quantity, back.BalanceBrl));
        Assert.True((await state.GetSnapshotAsync(ct)).GetValue<bool>(FirestorePortfolioRepository.PlanQuotesFlag));

        // The copy came back with the book, so the migration can still be undone.
        var again = (await repo.ReadArchiveAsync(Uid, "migrate", ct))!;
        Assert.Equal(copy.Prefix, again.Prefix);
        Assert.Equal(copy.Rows.OrderBy(t => t.Id), again.Rows.OrderBy(t => t.Id));
        var undo = PortfolioAttempt.Create("revert", ImportStatementUseCase.RevertAction, "migrate", restored.Coverage.Revision);
        Assert.True((await import.RevertAsync(Uid, "migrate", undo, ct)).Ok);
        var after = (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent();
        Assert.Equal(before.Transactions.OrderBy(t => t.Id), after.Transactions.OrderBy(t => t.Id));
    }

    // Copies of books without a plan keep the five counters older versions of the service accept.
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ACopyWithoutAPlanKeepsTheOlderFormat()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var (_, repo, user, _, before) = await Seed(false, "", false, ct);
        var id = before.Coverage!.ResetPreview!;
        var reset = await new ResetPortfolioUseCase(repo, repo).ExecuteAsync(Uid, new("ZERAR"), ct, id, before.Coverage.Revision);
        Assert.Equal((0, 0), (reset.Data!.DeletedCounts["planQuotes"], reset.Data.DeletedCounts["planMigrations"]));
        var manifest = await user.Collection("portfolioBackups").Document(id).GetSnapshotAsync(ct);
        string[] older = ["assets", "consolidated", "corporateEventOverrides", "customProducts", "transactions"];
        Assert.Equal(older, manifest.GetValue<Dictionary<string, long>>("counts").Keys.Order());
        Assert.Equal(older, manifest.GetValue<Dictionary<string, long>>("progress").Keys.Order());
        Assert.Equal("restored", (await repo.RestoreAsync(Uid, id, ct)).Status);
        Assert.Equal(before.Transactions, (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent().Transactions);
    }

    // What the AI wrote about the book goes with it, and is in no copy. The theses and the count of the day stay.
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task AResetDeletesTheTextsOfTheAiAndKeepsTheTheses()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var (db, repo, user, _, before) = await Seed(false, "", false, ct);
        var other = db.Collection("users").Document("other");
        string[] paths = ["letters/2027-S01", "letters/2027-S02", "answers/goal_gap", "compass/seen", "theses/ABCD3", "aiDays/2027-01-01"];
        foreach (var owner in new[] { user, other })
            foreach (var path in paths) await owner.Database.Document($"users/{owner.Id}/{path}").SetAsync(new { text = "PRIVATE_TEXT" }, cancellationToken: ct);
        async Task<string[]> Left(DocumentReference owner)
        {
            var found = await Task.WhenAll(paths.Select(p => db.Document($"users/{owner.Id}/{p}").GetSnapshotAsync(ct)));
            return [.. paths.Where((_, i) => found[i].Exists)];
        }
        var id = before.Coverage!.ResetPreview!;
        var reset = await new ResetPortfolioUseCase(repo, repo).ExecuteAsync(Uid, new("ZERAR"), ct, id, before.Coverage.Revision);
        Assert.True(reset.Ok);
        Assert.Equal(["theses/ABCD3", "aiDays/2027-01-01"], await Left(user));
        Assert.Equal(paths, await Left(other));
        var parts = await user.Collection("portfolioBackups").Document(id).Collection("parts").GetSnapshotAsync(ct);
        Assert.DoesNotContain("PRIVATE_TEXT", System.Text.Json.JsonSerializer.Serialize(parts.Documents.Select(p => p.GetValue<List<Dictionary<string, object>>>("items")
            .Select(i => i["group"] + "/" + i["id"] + string.Join(",", ((Dictionary<string, object>)i["data"]).Values)))));
        Assert.DoesNotContain("letters", reset.Data!.DeletedCounts.Keys);
        // A restore brings the book back, and not a text about it.
        Assert.Equal("restored", (await repo.RestoreAsync(Uid, id, ct)).Status);
        Assert.Equal(["theses/ABCD3", "aiDays/2027-01-01"], await Left(user));
    }

    // The copy becomes one row of a reset backup. A migration whose copy would not fit there writes nothing.
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task AMigrationWhoseCopyWouldNotFitAResetIsRefused()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var (_, repo, user, import, before) = await Seed(false, new string('n', FirestorePortfolioRepository.ArchiveLimit / 70), true, ct);
        var failure = await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            import.ExecuteAsync(Uid, Pdf, null, Migrate(before.Coverage!.Revision), ct, migrate: true));
        Assert.Contains("limite", failure.Message);
        Assert.Empty((await user.Collection("planMigrations").GetSnapshotAsync(ct)).Documents);
        Assert.Equal(before.Transactions, (await repo.ReadCompleteAsync(Uid, ct)).RequireCurrent().Transactions);
    }
}
