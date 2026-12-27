using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PortfolioMaintenanceTests
{
    [Trait("Category", "Integration"), Trait("Suite", "Recovery")]
    [IntegrationTheory("RECOVERY_24")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreAndPurgeShareAdmission(bool legacy)
    {
        Assert.Equal("127.0.0.1:18585", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-expiry-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var user = db.Collection("users").Document();
        var uid = user.Id;
        await user.SetAsync(new { ownerId = uid });
        var entry = user.Collection("transactions").Document("t");
        await entry.SetAsync(new
        {
            ownerId = uid,
            date = "2025-01-01",
            type = "Compra",
            ticker = "TEST3",
            assetClass = "Ações BR",
            quantity = 1,
            unitPrice = 10,
            totalBrl = 10
        });
        var client = new FirestorePortfolioRepository(db, () => 7);
        await new ReconcilePortfolioUseCase(client, client, client).ExecuteAsync(uid, default);
        var basis = await client.ReadCompleteAsync(uid, default);
        var id = basis.Coverage!.ResetPreview!;
        var manifest = user.Collection("portfolioBackups").Document(id);
        await client.ResetPortfolioCollectionsAsync(basis, default);
        if (legacy)
        {
            await manifest.UpdateAsync(new Dictionary<string, object>
            {
                ["clearedAt"] = FieldValue.Delete,
                ["retentionDays"] = FieldValue.Delete,
                ["retentionSeal"] = FieldValue.Delete
            });
            var deadline = (await manifest.GetSnapshotAsync()).GetValue<Timestamp>("expiresAt");
            Assert.Equal(deadline.ToDateTimeOffset(), (await client.ResetStatusAsync(uid, id, default))!.ExpiresAt);
            Assert.Equal("restored", (await client.RestoreAsync(uid, id, default)).Status);
            Assert.True((await entry.GetSnapshotAsync()).Exists);
            return;
        }
        var expires = (await client.ResetStatusAsync(uid, id, default))!.ExpiresAt;
        var purge = new FirestorePortfolioRepository(db) { Now = () => expires };
        var restore = new FirestorePortfolioRepository(db)
        {
            Now = () => expires.AddMilliseconds(-1),
            AfterTransferPart = (_, _) => throw new IOException()
        };
        async Task Admit()
        {
            try { await restore.RestoreAsync(uid, id, default); }
            catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.Aborted)
            {
                // Wait for the concurrent transaction before checking the winning state.
                Console.WriteLine("Restore transaction aborted under contention");
            }
            catch (IOException) { }
            catch (PortfolioConflictException) { }
        }
        await Task.WhenAll(Admit(), purge.RunMaintenanceAsync(false, true, Console.WriteLine, default));
        var phase = (await manifest.GetSnapshotAsync()).GetValue<string>("status");
        if (phase == "cleared")
        {
            // Neither transaction committed. The next scheduled sweep must still be able to dispose.
            Assert.Single((await manifest.Collection("parts").GetSnapshotAsync()).Documents);
            Assert.False((await entry.GetSnapshotAsync()).Exists);
            await purge.RunMaintenanceAsync(true, true, Console.WriteLine, default);
            phase = (await manifest.GetSnapshotAsync()).GetValue<string>("status");
            Assert.Equal("purging", phase);
        }
        Assert.Contains(phase, new[] { "restoring", "purging" });
        Assert.Equal(phase == "restoring", (await manifest.Collection("parts").GetSnapshotAsync()).Count > 0);
        await purge.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        Assert.Equal(phase == "restoring", (await entry.GetSnapshotAsync()).Exists);
        var revision = await user.Collection("consolidated").Document("revision").GetSnapshotAsync();
        Assert.False(revision.ContainsField("transfer"));
        Assert.False(revision.ContainsField("restoreId"));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Recovery")]
    [IntegrationFact("RECOVERY_24")]
    public async Task RecoveryContentionAndExpiry()
    {
        Assert.Equal("127.0.0.1:18585", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-race-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var user = db.Collection("users").Document();
        var uid = user.Id;
        await user.SetAsync(new { ownerId = uid });
        var ledger = user.Collection("transactions");
        foreach (var chunk in Enumerable.Range(0, 850).Chunk(400))
        {
            var batch = db.StartBatch();
            foreach (var i in chunk)
                batch.Create(ledger.Document($"t{i:D5}"), new
                {
                    ownerId = uid,
                    date = "2025-01-01",
                    type = "Compra",
                    ticker = "TEST3",
                    assetClass = "Ações BR",
                    quantity = 1,
                    unitPrice = 10,
                    totalBrl = 10
                });
            await batch.CommitAsync();
        }
        var now = DateTimeOffset.UtcNow.AddDays(-8);
        var days = 7;
        var client = new FirestorePortfolioRepository(db, () => days)
        {
            Now = () => now,
            AfterTransferPart = (_, _) => throw new IOException()
        };
        await new ReconcilePortfolioUseCase(client, client, client).ExecuteAsync(uid, default);
        var basis = await client.ReadCompleteAsync(uid, default);
        var id = basis.Coverage!.ResetPreview!;
        var manifest = user.Collection("portfolioBackups").Document(id);
        var revision = user.Collection("consolidated").Document("revision");
        var staged = new FirestorePortfolioRepository(db, () => days)
        {
            Now = () => now,
            AfterBackupPart = _ => throw new IOException()
        };
        await Assert.ThrowsAsync<IOException>(() => staged.ResetPortfolioCollectionsAsync(basis, default));
        await staged.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        Assert.Equal(850, (await ledger.GetSnapshotAsync()).Count);
        Assert.False((await revision.GetSnapshotAsync()).ContainsField("transfer"));
        await Assert.ThrowsAsync<IOException>(() => client.ResetPortfolioCollectionsAsync(basis, default));
        days = 1;
        now = DateTimeOffset.UtcNow;
        var worker = new FirestorePortfolioRepository(db, () => days);
        var worker2 = new FirestorePortfolioRepository(db);
        var messages = new List<string>();
        async Task Isolated()
        {
            messages.Clear();
            await worker.RunMaintenanceAsync(true, true, messages.Add, default);
            Assert.Contains(messages, x => x.StartsWith("isolated"));
            Assert.Equal(1, (await revision.GetSnapshotAsync()).GetValue<int>("cursor"));
            Assert.Equal(450, (await ledger.GetSnapshotAsync()).Count);
        }
        var part = manifest.Collection("parts").Document("000001");
        var copy = (await part.GetSnapshotAsync()).ToDictionary();
        await part.DeleteAsync();
        await Isolated();
        await part.SetAsync(copy);
        await manifest.UpdateAsync("retentionDays", 1);
        await Isolated();
        await manifest.UpdateAsync("retentionDays", 7);
        var state = (await revision.GetSnapshotAsync()).ToDictionary();
        foreach (var (key, value) in new (string, object)[] { ("transferSeal", "invalid"),
            ("ownerId", "foreign"), ("revision", basis.Coverage.Revision + 2), ("transfer", "other") })
        {
            await revision.UpdateAsync(key, value);
            await Isolated();
            await revision.SetAsync(state);
        }
        await worker.RunMaintenanceAsync(false, false, Console.WriteLine, default);
        Assert.Equal(450, (await ledger.GetSnapshotAsync()).Count);
        bool retryAfterContention = false;
        async Task Replay()
        {
            try { await worker2.ResumeResetAsync(uid, id, basis.Coverage.Revision, default); }
            catch (Grpc.Core.RpcException error) when (error.StatusCode == Grpc.Core.StatusCode.Aborted)
            {
                // The emulator can abort a transaction when all three contenders hold read locks.
                retryAfterContention = true;
            }
            catch (PortfolioConflictException) { /* A competing commit can invalidate an earlier read. */ }
        }
        await Task.WhenAll(worker.RunMaintenanceAsync(true, true, Console.WriteLine, default),
            worker2.RunMaintenanceAsync(true, true, Console.WriteLine, default), Replay());
        if (retryAfterContention)
        {
            // Redeliver after all contenders settle. Only a verified single revision may pass.
            await worker.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        }
        var cleared = await client.ResetStatusAsync(uid, id, default);
        Assert.Equal("cleared", cleared!.Status);
        Assert.True(cleared.ExpiresAt > now.AddDays(6));
        Assert.Equal(basis.Coverage.Revision + 1, (await revision.GetSnapshotAsync()).GetValue<long>("revision"));
        now = cleared.ExpiresAt;
        await Assert.ThrowsAsync<PortfolioConflictException>(() => client.RestoreAsync(uid, id, default));
        now = cleared.ExpiresAt.AddMilliseconds(-1);
        await Assert.ThrowsAsync<IOException>(() => client.RestoreAsync(uid, id, default));
        now = cleared.ExpiresAt.AddDays(1);
        // Reach the last committed batch without publishing. A legacy SDK may have
        // written a trailing document, or changed an existing one without changing count.
        for (var cursor = 2; cursor <= 3; cursor++)
            await Assert.ThrowsAsync<IOException>(() => client.RestoreAsync(uid, id, default));
        var extra = ledger.Document("zzz");
        await extra.CreateAsync(new { ownerId = uid });
        var expired = new FirestorePortfolioRepository(db) { Now = () => now };
        async Task RejectFinalPublication()
        {
            await Assert.ThrowsAsync<PortfolioConflictException>(() => expired.RestoreAsync(uid, id, default));
            Assert.Equal("restoring", (await manifest.GetSnapshotAsync()).GetValue<string>("status"));
            Assert.Equal(3, (await revision.GetSnapshotAsync()).GetValue<int>("cursor"));
            await Assert.ThrowsAsync<PortfolioConflictException>(() => expired.ReadCompleteAsync(uid, default));
        }
        await RejectFinalPublication();
        await extra.DeleteAsync();
        var first = ledger.Document("t00000");
        var original = (await first.GetSnapshotAsync()).ToDictionary();
        await first.UpdateAsync("quantity", 2);
        await RejectFinalPublication();
        await first.DeleteAsync();
        await RejectFinalPublication();
        await first.CreateAsync(original);
        await expired.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        Assert.Equal(850, (await ledger.GetSnapshotAsync()).Count);
        Assert.Equal("restored", (await manifest.GetSnapshotAsync()).GetValue<string>("status"));
        Assert.Equal(basis.Coverage.Revision + 2, (await revision.GetSnapshotAsync()).GetValue<long>("revision"));
        await expired.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        Assert.Equal("purging", (await manifest.GetSnapshotAsync()).GetValue<string>("status"));
        var restarted = new FirestorePortfolioRepository(db) { Now = () => now };
        await restarted.RunMaintenanceAsync(true, true, Console.WriteLine, default);
        Assert.False((await manifest.GetSnapshotAsync()).Exists);
        await part.SetAsync(copy);
        await restarted.RunMaintenanceAsync(true, true, messages.Add, default);
        Assert.Contains("orphan", messages);
        Assert.True((await part.GetSnapshotAsync()).Exists);
    }
}
