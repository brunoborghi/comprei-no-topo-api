using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class PortfolioBackupTests
{
    [Theory]
    [InlineData(401)]
    [InlineData(850)]
    [InlineData(5001)]
    [InlineData(20000)]
    public async Task BackupAndRecovery(int size)
    {
        if (Environment.GetEnvironmentVariable("TEST_BACKUP") != "1") return;
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"), new[] { "127.0.0.1:18585", "127.0.0.1:18586" });
        var db = new FirestoreDbBuilder { ProjectId = "demo-reset-" + size, DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var user = db.Collection("users").Document();
        var other = db.Collection("users").Document();
        var uid = user.Id;
        await other.SetAsync(new { ownerId = other.Id, marker = 42 });
        await user.SetAsync(new { ownerId = uid, theme = "dark", classTargets = new { br = 60 }, cerradoNotes = new { TEST3 = 3 }, role = "basic" });
        await user.Collection("customProducts").Document("p").SetAsync(new { code = "TEST", extra = "keep" });
        await user.Collection("corporateEventOverrides").Document("o").SetAsync(new { ticker = "TEST3" });
        await user.Collection("priceAlerts").Document("a").SetAsync(new { ticker = "TEST3" });
        var ledger = user.Collection("transactions");
        foreach (var chunk in Enumerable.Range(0, size).Chunk(400))
        {
            var batch = db.StartBatch();
            foreach (var i in chunk)
                batch.Create(ledger.Document($"t{i:D5}"), new { ownerId = uid, date = "2025-01-01", type = "Compra",
                    ticker = "TEST3", assetClass = "Ações BR", quantity = 1, unitPrice = 10, totalBrl = 10, notes = "synthetic" });
            await batch.CommitAsync();
        }
        var days = 7;
        var repo = new FirestorePortfolioRepository(db, () => days);
        await new ReconcilePortfolioUseCase(repo).ExecuteAsync(uid, default);
        var basis = await repo.ReadCompleteAsync(uid, default);
        var id = basis.Coverage!.ResetPreview!;
        var manifest = user.Collection("portfolioBackups").Document(id);
        Assert.True(basis.Coverage.ResetEnabled);
        if (size == 20000)
        {
            foreach (var retention in new[] { 0, 7, 7, 0 })
            {
                days = retention;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var current = await repo.ReadCompleteAsync(uid, default);
                Assert.Equal(days > 0, current.Coverage!.ResetEnabled);
                Console.WriteLine($"PREVIEW23 {days} {timer.ElapsedMilliseconds}");
            }
            days = 7;
        }
        var broken = new FirestorePortfolioRepository(db, () => days)
        {
            AfterBackupPart = n => { if (n == 400) throw new IOException(); }
        };
        await Assert.ThrowsAsync<IOException>(() => broken.ResetPortfolioCollectionsAsync(basis, default));
        Assert.Equal(400, (await repo.ResetStatusAsync(uid, id, default))!.Progress["transactions"]);
        Assert.Null(await repo.ResetStatusAsync(other.Id, id, default));
        Assert.Equal(size, (await ledger.GetSnapshotAsync()).Count);
        var original = (await manifest.GetSnapshotAsync()).ToDictionary();
        async Task Reject(string field, object value)
        {
            await manifest.UpdateAsync(field, value);
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResetPortfolioCollectionsAsync(basis, default));
            Assert.Equal(size, (await ledger.GetSnapshotAsync()).Count);
            Assert.True((await user.Collection("priceAlerts").Document("a").GetSnapshotAsync()).Exists);
            Assert.Equal("dark", (await user.GetSnapshotAsync()).GetValue<string>("theme"));
            await manifest.SetAsync(original);
        }
        if (size == 5001)
        {
            await Reject("parts", 1);
            await Reject("progress.transactions", 0);
            await Reject("progress.assets", int.MaxValue);
            await Reject("counts.transactions", 5000);
            Assert.Single((await manifest.Collection("parts").GetSnapshotAsync()).Documents);
        }
        if (size == 401)
        {
            await Reject("ownerId", other.Id);
            await Reject("revision", 2);
            await Reject("expiresAt", DateTime.UtcNow.AddDays(-1));
            var first = manifest.Collection("parts").Document("000000");
            var data = (await first.GetSnapshotAsync()).ToDictionary();
            await first.DeleteAsync();
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResetPortfolioCollectionsAsync(basis, default));
            await first.SetAsync(data);
            await first.UpdateAsync("checksum", "bad");
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResetPortfolioCollectionsAsync(basis, default));
            await first.SetAsync(data);
        }
        days = 0;
        await Assert.ThrowsAsync<FirestoreUnavailableException>(() => repo.ResetPortfolioCollectionsAsync(basis, default));
        days = 7;
        var simulateCrash = size == 5001 || size == 20000 && Environment.GetEnvironmentVariable("INTERRUPT_23") == "1";
        var checkpoint = size == 20000 ? 25 : 3;
        var initialAlloc = GC.GetTotalAllocatedBytes();
        var timerReset = System.Diagnostics.Stopwatch.StartNew();
        var interrupted = new FirestorePortfolioRepository(db, () => days)
        {
            BackupMeasured = (parts, bytes) => Console.WriteLine($"COPY23 {size} {parts} {bytes}"),
            AfterTransferPart = (phase, index) =>
            {
                if (index != checkpoint) return;
                Console.WriteLine($"STOP23 {size} {phase} {index}");
                throw new IOException();
            }
        };
        if (simulateCrash)
        {
            await Assert.ThrowsAsync<IOException>(() => interrupted.ResetPortfolioCollectionsAsync(basis, default));
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, default));
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResumeResetAsync(uid, id, basis.Coverage.Revision + 1, default));
            Assert.Equal("cleared", (await repo.ResumeResetAsync(uid, id, basis.Coverage.Revision, default))!.Status);
        }
        else await new ResetPortfolioUseCase(repo).ExecuteAsync(uid, new("ZERAR"), default, id, basis.Coverage.Revision);
        Console.WriteLine($"RESET23 {size} {timerReset.ElapsedMilliseconds} allocated={GC.GetTotalAllocatedBytes()-initialAlloc}");
        Assert.Equal("cleared", (await repo.ResumeResetAsync(uid, id, basis.Coverage.Revision, default))!.Status);
        int lastBatch = 0;
        var recovery = new FirestorePortfolioRepository(db) { AfterTransferPart = (_, n) => lastBatch = n };
        Assert.Equal("cleared", (await recovery.ResetStatusAsync(uid, id, default))!.Status);
        Assert.Empty((await ledger.GetSnapshotAsync()).Documents);
        var cleared = (await recovery.ReadCompleteAsync(uid, default)).Coverage!;
        Assert.Equal(id, cleared.RestoreId);
        Assert.Equal(basis.Coverage.Revision + 1, cleared.ImportEpoch);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => recovery.RestoreAsync(other.Id, id, default));
        var newer = ledger.Document("new");
        await newer.SetAsync(new { marker = 1 });
        await Assert.ThrowsAsync<PortfolioConflictException>(() => recovery.RestoreAsync(uid, id, default));
        await newer.DeleteAsync();
        await user.UpdateAsync("role", "updated");
        initialAlloc = GC.GetTotalAllocatedBytes();
        var recoveryTimer = System.Diagnostics.Stopwatch.StartNew();
        if (simulateCrash)
        {
            await Assert.ThrowsAsync<IOException>(() => interrupted.RestoreAsync(uid, id, default));
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, default));
            Assert.Equal("restoring", (await repo.ResetStatusAsync(uid, id, default))!.Status);
        }
        var restoreStart = System.Diagnostics.Stopwatch.GetTimestamp();
        await recovery.RestoreAsync(uid, id, default);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(restoreStart);
        Console.WriteLine($"RESTORE23 {size} {elapsed.TotalMilliseconds:F2} ms");
        Console.WriteLine($"FULL23 {size} {lastBatch} {recoveryTimer.ElapsedMilliseconds} allocated={GC.GetTotalAllocatedBytes()-initialAlloc}");
        Assert.Equal("restored", (await recovery.RestoreAsync(uid, id, default)).Status);
        var restored = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.NotNull(basis.ConsolidatedSummary!.Returns);
        Assert.Equal(basis.ConsolidatedSummary.Returns.Revision, restored.ConsolidatedSummary!.Returns!.Revision);
        Assert.Equal(basis.Coverage.ImportEpoch, restored.Coverage!.ImportEpoch);
        Assert.Equal(size, restored.Transactions.Count);
        Assert.Equal(basis.Coverage.Revision + 2, restored.Coverage.Revision);
        Assert.Equal(basis.Transactions.OrderBy(t => t.Id), restored.Transactions.OrderBy(t => t.Id));
        Console.WriteLine($"VERIFIED23 {size} {restored.Coverage.Revision} {restored.ConsolidatedSummary.TotalInvestedBrl}");
        Assert.Equal(size, restored.Assets.Single().Quantity);
        Assert.Equal((size + 2 + 399) / 400, lastBatch);
        Assert.False((await user.Collection("consolidated").Document("revision").GetSnapshotAsync()).ContainsField("transfer"));
        Assert.Equal(10 * size, restored.ConsolidatedSummary!.TotalInvestedBrl);
        Assert.Single(restored.CustomProducts);
        Assert.Single(restored.PriceAlerts);
        Assert.Single(restored.CorporateEventOverrides);
        Assert.Equal(60, restored.ClassTargets["br"]);
        Assert.Equal("keep", (await user.Collection("customProducts").Document("p").GetSnapshotAsync()).GetValue<string>("extra"));
        var profile = await user.GetSnapshotAsync();
        Assert.Equal("updated", profile.GetValue<string>("role"));
        Assert.Equal(3, profile.GetValue<int>("cerradoNotes.TEST3"));
        Assert.Equal("dark", profile.GetValue<string>("theme"));
        Assert.Equal(42, (await other.GetSnapshotAsync()).GetValue<int>("marker"));
    }
}
