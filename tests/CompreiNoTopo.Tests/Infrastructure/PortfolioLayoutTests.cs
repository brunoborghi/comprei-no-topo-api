using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;
using System.Net.Http.Json;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    private static FirestoreDb LayoutDatabase()
    {
        Assert.Equal("127.0.0.1:18591", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        return new FirestoreDbBuilder
        {
            ProjectId = "demo-layout-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
    }

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task MarkedAccountWritesRealIdsAndPreservesReceipt()
    {
        var db = LayoutDatabase();
        var repo = new FirestorePortfolioRepository(db);
        using var host = Host(repo);
        using var client = Client(host);
        var owner = (await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Base)).GetProperty("ownerId").GetString()!;
        var user = db.Collection("users").Document(owner);
        var state = user.Collection("consolidated").Document("revision");
        await state.CreateAsync(new { ownerId = owner, revision = 0, transactions = 0, assets = 0, reset = true, ledgerLayout = 1 });
        var first = await Receipt(await Send(client, "first", 0));
        var id = first.GetProperty("transactionId").GetString()!;
        var block = Assert.Single((await user.Collection("transactions").GetSnapshotAsync()).Documents);
        Assert.True(block.ContainsField(new FieldPath("rows", id)));
        Assert.Equal(1, (await state.GetSnapshotAsync()).GetValue<int>("ledgerLayout"));
        Assert.Equal(first.GetRawText(), (await Receipt(await Send(client, "first", 0))).GetRawText());
        Assert.Equal(id, Assert.Single((await new FirestorePortfolioRepository(db).ReadCompleteAsync(owner, default)).Transactions).Id);
    }

    [Fact]
    public void BoundBlocksByBytesAndRowsWithoutDroppingUnknownFields()
    {
        DailyLedger.Item Row(int i, int size) => new($"tx.{i:D3}", new()
        {
            ["ownerId"] = "A",
            ["type"] = "Compra",
            ["date"] = "2026-01-10",
            ["noteV2"] = new string('x', size)
        });
        var split = DailyLedger.Pack("A", [Row(0, 34000), Row(1, 34000)]).ToList();
        Assert.Equal(2, split.Count);
        Assert.All(split, b => Assert.InRange(b.Weight, 34000, 65536));
        Assert.Equal(2, DailyLedger.Pack("A", Enumerable.Range(0, 17).Select(i => Row(i, 10))).Count());
        Assert.Throws<PortfolioConflictException>(() => DailyLedger.Pack("A", [Row(0, 65536)]).ToList());
        Assert.Throws<PortfolioConflictException>(() => DailyLedger.Pack("B", [Row(0, 5)]).ToList());
    }

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ImportStopResetAndRestoreUseLogicalCounts()
    {
        var db = LayoutDatabase();
        const string uid = "portfolio";
        var user = db.Collection("users").Document(uid);
        var state = user.Collection("consolidated").Document("revision");
        await state.CreateAsync(new { ownerId = uid, revision = 0, transactions = 0, assets = 0, reset = true, ledgerLayout = 1 });
        var repo = new FirestorePortfolioRepository(db, () => 14);
        ImportBatch Batch(int i) => new(1, 850, i, i, Enumerable.Range(400 * i + 1, i == 2 ? 50 : 400)
            .Select(n => new ImportLine(n, "distinct", Buy with { ExternalId = $"op-{n}" })).ToList());
        var importer = new ImportBatchUseCase(repo, repo, repo);
        var receipt = await importer.ExecuteAsync(uid, "batch", Batch(0), default);
        Assert.Equal(receipt, await importer.ExecuteAsync(uid, "batch", Batch(0), default));
        var restarted = new FirestorePortfolioRepository(db, () => 14);
        importer = new(restarted, restarted, restarted);
        for (int i = 1; i < 3; i++) await importer.ExecuteAsync(uid, "batch", Batch(i), default);
        var before = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.Equal(850, before.Transactions.Count);
        Assert.Equal(850, before.Transactions.Select(t => t.ExternalId).Distinct().Count());
        var physical = await user.Collection("transactions").GetSnapshotAsync();
        Assert.InRange(physical.Count, 54, 120);
        var id = before.Coverage!.ResetPreview!;
        var stop = new FirestorePortfolioRepository(db, () => 14)
        {
            AfterBackupPart = _ => throw new OperationCanceledException()
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => stop.ResetPortfolioCollectionsAsync(before, default));
        Assert.Equal(850, (await repo.ReadCompleteAsync(uid, default)).Transactions.Count);
        var status = await repo.ResetStatusAsync(uid, id, default);
        Assert.Equal(850, status!.Counts["transactions"]);
        var crash = new FirestorePortfolioRepository(db, () => 14)
        {
            AfterTransferPart = (_, _) => throw new OperationCanceledException()
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => crash.ResetPortfolioCollectionsAsync(before, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, default));
        var cleared = await repo.ResumeResetAsync(uid, id, before.Coverage.Revision, default);
        Assert.Equal("cleared", cleared!.Status);
        Assert.Empty((await repo.ReadCompleteAsync(uid, default)).Transactions);
        await Assert.ThrowsAsync<OperationCanceledException>(() => crash.RestoreAsync(uid, id, default));
        var restored = await restarted.RestoreAsync(uid, id, default);
        Assert.Equal("restored", restored.Status);
        Assert.Equal(850, restored.Counts["transactions"]);
        var after = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.Equal(before.Transactions, after.Transactions);
        Assert.Equal(before.Coverage.ImportEpoch, after.Coverage!.ImportEpoch);
        Assert.Equal(before.Coverage.Revision + 2, after.Coverage.Revision);
        Assert.Equal(850, (await repo.ReadImportAsync(uid, "batch", default))!.Confirmed);
        Assert.Equal(physical.Count, (await user.Collection("transactions").GetSnapshotAsync()).Count);
    }

    private static async Task<(DocumentReference User, FirestorePortfolioRepository Repo)> Legacy(int count)
    {
        var db = LayoutDatabase();
        var repo = new FirestorePortfolioRepository(db, () => 14, reuseCommandReads: true);
        var user = db.Collection("users").Document("owner");
        foreach (var chunk in Enumerable.Range(0, count).Chunk(300))
        {
            var batch = db.StartBatch();
            foreach (var i in chunk)
            {
                batch.Create(user.Collection("transactions").Document($"id.{i:D5}"), new
                {
                    ownerId = user.Id,
                    date = i % 3 == 0 ? "2025-01-05" : "2025-01-06",
                    type = "Compra",
                    ticker = "SYN3",
                    assetClass = "Ações BR",
                    quantity = 1,
                    unitPrice = 10,
                    totalBrl = 10,
                    extra = new { code = i, nested = new byte[] { 5, 8 } },
                    createdAt = FieldValue.ServerTimestamp
                });
            }
            await batch.CommitAsync();
        }
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(user.Id, default);
        return (user, repo);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ConversionFencesPartialDataAndRevertsTheLatestBook()
    {
        var (user, repo) = await Legacy(435);
        var db = user.Database;
        var uid = user.Id;
        var before = (await repo.ReadOpeningAsync(uid, default)).RequireCurrent();
        var revision = before.Coverage!.Revision;
        var state = user.Collection("consolidated").Document("revision");
        var stamp = (await state.GetSnapshotAsync()).UpdateTime;
        var plan = await repo.ConvertLedgerAsync(uid, revision, true, false, default);
        Assert.Equal(435, plan.Rows);
        Assert.Equal(435, plan.DocumentsBefore);
        Assert.Equal(29, plan.DocumentsAfter);
        Assert.Equal(stamp, (await state.GetSnapshotAsync()).UpdateTime);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ConvertLedgerAsync(uid, revision + 1, true, true, default));
        var stop = new FirestorePortfolioRepository(db) { AfterLayoutBatch = _ => throw new OperationCanceledException() };
        await Assert.ThrowsAsync<OperationCanceledException>(() => stop.ConvertLedgerAsync(uid, revision, true, true, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadOpeningAsync(uid, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadSummaryAsync(uid, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.CommitAsync(before, [], null,
            before.Assets, before.ConsolidatedSummary!, default));
        var restarted = new FirestorePortfolioRepository(db);
        await restarted.ConvertLedgerAsync(uid, revision, true, true, default);
        var converted = (await repo.ReadOpeningAsync(uid, default)).RequireCurrent();
        Assert.Equal(before.Transactions, converted.Transactions);
        Assert.Equal(revision, converted.Coverage!.Revision);
        Assert.NotEqual(before.Coverage.ReadToken, converted.Coverage.ReadToken);
        Assert.Equal(before.ConsolidatedSummary!.TotalInvestedBrl, converted.ConsolidatedSummary!.TotalInvestedBrl);
        Assert.Equal(0, (await repo.ConvertLedgerAsync(uid, revision, true, true, default)).Batches);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.CommitAsync(before, [], null,
            before.Assets, before.ConsolidatedSummary!, default));
        var deleted = await new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync(uid, "id.00045", default);
        Assert.True(deleted.Found);
        var item = new ImportLine(1, "distinct", Buy with { Date = "2024-12-03", ExternalId = "after" });
        var receipt = await new ImportBatchUseCase(repo, repo, repo).ExecuteAsync(uid, "after-file",
            new(1, 1, 0, revision + 1, [item]), default);
        var latest = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        var page = await repo.ReadPageAsync(uid, new(2026, 1, 31), new(Size: 7), null, default);
        Assert.NotNull(page?.NextCursor);
        var next = await repo.ReadPageAsync(uid, new(2026, 1, 31), new(Size: 7), page.NextCursor, default);
        Assert.Equal(latest.Transactions.OrderByDescending(x => x.Date).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Take(14).Select(x => x.Id), page.Rows.Concat(next!.Rows).Select(x => x.Id));
        var now = latest.Coverage!.Revision;
        await Assert.ThrowsAsync<OperationCanceledException>(() => stop.ConvertLedgerAsync(uid, now, false, true, default));
        await restarted.ConvertLedgerAsync(uid, now, false, true, default);
        var rolled = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.Equal(latest.Transactions, rolled.Transactions);
        Assert.Contains(rolled.Transactions, x => x.ExternalId == "after");
        Assert.DoesNotContain(rolled.Transactions, x => x.Id == "id.00045");
        Assert.Equal(receipt, Assert.Single((await restarted.ReadImportAsync(uid, "after-file", default))!.Batches));
        var legacy = await user.Collection("transactions").GetSnapshotAsync();
        Assert.Equal(435, legacy.Count);
        Assert.All(legacy.Documents, d => Assert.False(d.ContainsField("rows")));
        Assert.Equal(new byte[] { 5, 8 }, legacy.Documents.First(d => d.Id == "id.00011").GetValue<byte[]>("extra.nested"));
        Assert.False((await state.GetSnapshotAsync()).ContainsField("ledgerLayout"));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task InterruptedConversionCanBeAbortedButNeverSealsDivergence()
    {
        var (user, repo) = await Legacy(350);
        var before = await repo.ReadCompleteAsync(user.Id, default);
        var version = before.Coverage!.Revision;
        var stop = new FirestorePortfolioRepository(user.Database) { AfterLayoutBatch = _ => throw new OperationCanceledException() };
        Task Interrupt() => Assert.ThrowsAsync<OperationCanceledException>(() =>
            stop.ConvertLedgerAsync(user.Id, version, true, true, default));
        await Interrupt();
        await repo.ConvertLedgerAsync(user.Id, version, false, true, default);
        Assert.Equal(before.Transactions, (await repo.ReadCompleteAsync(user.Id, default)).RequireCurrent().Transactions);
        await Interrupt();
        var sample = (await user.Collection("transactions").Limit(1).GetSnapshotAsync()).Documents.Single();
        await sample.Reference.UpdateAsync("changed", true);
        foreach (var target in new[] { true, false })
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ConvertLedgerAsync(user.Id, version, target, true, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(user.Id, default));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ToolRequiresAnExplicitTargetAndRunsInTheNamedEmulator()
    {
        var (user, repo) = await Legacy(64);
        var db = user.Database;
        Task<LedgerConversion> Invoke(string target, string mode, string? owner) =>
            CompreiNoTopo.LedgerLayout.LedgerTool.RunAsync(
                [db.ProjectId, db.DatabaseId, "1", target, mode], owner, default);
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("blocks", "--apply", null));
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("blocks", "--run", user.Id));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => Invoke("blocks", "--apply", "another"));
        Assert.False((await Invoke("blocks", "--plan", user.Id)).Applied);
        Assert.True((await Invoke("blocks", "--apply", user.Id)).Applied);
        var source = await repo.ReadCompleteAsync(user.Id, default);
        Assert.Equal(64, source.RequireCurrent().Transactions.Count);
        Assert.True((await Invoke("individual", "--apply", user.Id)).Applied);
        Assert.Equal(source.Transactions, (await repo.ReadCompleteAsync(user.Id, default)).Transactions);
    }
}
