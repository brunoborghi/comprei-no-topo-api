using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class PortfolioBackupTests
{
    // Run only against a clean loopback emulator. No application credentials are used.
    [Trait("Category", "Integration"), Trait("Suite", "Optional")]
    [IntegrationFact("STOP_24", null)]
    public async Task DisposableRecoveryHost()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("PHYSICAL_24"));
        var stop = int.Parse(Environment.GetEnvironmentVariable("STOP_24")!);
        Assert.Equal("127.0.0.1:18585", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var size = int.Parse(Environment.GetEnvironmentVariable("SIZE_24")!);
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-physical-" + size,
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var worker = new FirestorePortfolioRepository(db)
        {
            AfterTransferPart = (_, n) =>
            {
                if (n == stop) System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
        };
        // Maintenance runs on demand. Opening the HTTP host no longer starts a sweep.
        // Use the same recovery path as the parent, in this disposable process only.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await worker.RunMaintenanceAsync(true, false, Console.WriteLine, timeout.Token);
        Assert.Fail("Stop checkpoint not reached");
    }

    private static async Task StopWorker(int size, int stop)
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(PortfolioBackupTests).Assembly.Location);
        start.ArgumentList.Add("--Tests:DisposableRecoveryHost");
        start.Environment["STOP_24"] = stop.ToString();
        start.Environment["SIZE_24"] = size.ToString();
        using var process = System.Diagnostics.Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await process.WaitForExitAsync(timeout.Token);
        Assert.NotEqual(0, process.ExitCode);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Recovery")]
    [IntegrationTheory("TEST_BACKUP")]
    [InlineData(401)]
    [InlineData(850)]
    [InlineData(5001)]
    [InlineData(20000)]
    public async Task BackupAndRecovery(int size)
    {
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"), new[] { "127.0.0.1:18585", "127.0.0.1:18586" });
        var physical = Environment.GetEnvironmentVariable("PHYSICAL_24") == "1";
        var db = new FirestoreDbBuilder
        {
            ProjectId = (physical ? "demo-physical-" : "demo-reset-") + size,
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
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
                batch.Create(ledger.Document($"t{i:D5}"), new
                {
                    ownerId = uid,
                    date = "2025-01-01",
                    type = "Compra",
                    ticker = "TEST3",
                    assetClass = "Ações BR",
                    quantity = 1,
                    unitPrice = 10,
                    totalBrl = 10,
                    notes = "synthetic"
                });
            await batch.CommitAsync();
        }
        var days = 7;
        var repo = new FirestorePortfolioRepository(db, () => days);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
        var basis = await repo.ReadCompleteAsync(uid, default);
        var id = basis.Coverage!.ResetPreview!;
        var manifest = user.Collection("portfolioBackups").Document(id);
        Assert.True(basis.Coverage.ResetEnabled);
        if (size == 20000 && !physical && Environment.GetEnvironmentVariable("BENCH_24") != "1")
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
        var autonomous = physical || Environment.GetEnvironmentVariable("RECOVERY_24") == "1";
        var simulateCrash = autonomous || size == 5001 || size == 20000 && Environment.GetEnvironmentVariable("INTERRUPT_23") == "1";
        var checkpoint = physical ? 1 : size == 20000 ? 25 : size == 5001 ? 3 : 1;
        var initialAlloc = GC.GetTotalAllocatedBytes();
        var timerReset = System.Diagnostics.Stopwatch.StartNew();
        var interrupted = new FirestorePortfolioRepository(db, () => days)
        {
            BackupMeasured = (parts, bytes) => Console.WriteLine($"COPY23 {size} {parts} {bytes}"),
            Now = () => autonomous ? DateTimeOffset.UtcNow.AddDays(-6) : DateTimeOffset.UtcNow,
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
            if (autonomous)
            {
                days = 0;
                await ResumeWithoutClient(new FirestorePortfolioRepository(db), "cleared");
                Assert.True((await repo.ResetStatusAsync(uid, id, default))!.ExpiresAt > DateTimeOffset.UtcNow.AddDays(6));
            }
            Assert.Equal("cleared", (await repo.ResumeResetAsync(uid, id, basis.Coverage.Revision, default))!.Status);
        }
        else await new ResetPortfolioUseCase(repo, repo).ExecuteAsync(uid, new("ZERAR"), default, id, basis.Coverage.Revision);
        Console.WriteLine($"RESET23 {size} {timerReset.ElapsedMilliseconds} allocated={GC.GetTotalAllocatedBytes() - initialAlloc}");
        Assert.Equal("cleared", (await repo.ResumeResetAsync(uid, id, basis.Coverage.Revision, default))!.Status);
        int lastBatch = 0;
        var resumed = new System.Diagnostics.Stopwatch();
        var recovery = new FirestorePortfolioRepository(db)
        {
            AfterTransferPart = (_, n) =>
            {
                lastBatch = n;
                if (n == (size + 2 + 399) / 400) Console.WriteLine($"LAST24 {size} {resumed.ElapsedMilliseconds}");
            },
            MeasureTransfer = (stage, duration) => Console.WriteLine($"PHASE24 {size} {stage} {duration.TotalMilliseconds:F1}")
        };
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
        resumed.Start();
        if (autonomous) await ResumeWithoutClient(recovery, "restored");
        else await recovery.RestoreAsync(uid, id, default);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(restoreStart);
        Console.WriteLine($"RESTORE23 {size} {elapsed.TotalMilliseconds:F2} ms");
        Console.WriteLine($"FULL23 {size} {lastBatch} {recoveryTimer.ElapsedMilliseconds} allocated={GC.GetTotalAllocatedBytes() - initialAlloc}");
        Assert.Equal("restored", (await recovery.RestoreAsync(uid, id, default)).Status);
        var readTimer = System.Diagnostics.Stopwatch.StartNew();
        var restored = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Console.WriteLine($"READ24 {size} {readTimer.ElapsedMilliseconds} peakProcessBytes={System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64}");
        Assert.NotNull(basis.ConsolidatedSummary!.Returns);
        Assert.Equal(basis.ConsolidatedSummary.Returns.Revision, restored.ConsolidatedSummary!.Returns!.Revision);
        Assert.Equal(basis.Coverage.ImportEpoch, restored.Coverage!.ImportEpoch);
        Assert.Equal(size, restored.Transactions.Count);
        Assert.Equal(basis.Coverage.Revision + 2, restored.Coverage.Revision);
        Assert.Equal(basis.Transactions.OrderBy(t => t.Id), restored.Transactions.OrderBy(t => t.Id));
        Console.WriteLine($"VERIFIED23 {size} {restored.Coverage.Revision} {restored.ConsolidatedSummary.TotalInvestedBrl}");
        Assert.Equal(size, restored.Assets.Single().Quantity);
        if (Environment.GetEnvironmentVariable("CROSS_24") == "1")
        {
            var page = LedgerQuery.Build(restored, uid, new(2025, 12, 31), new(Size: 200));
            Assert.Equal(restored.Coverage.Revision, page.Revision);
            Assert.Equal(size, page.KnownCount);
            Assert.Equal(size * 10m, page.KnownAmountBrl);
            Assert.Equal(size, Assert.Single(page.Months, m => m.Month == "2025-01").Count);
            var csv = (await new ExportPortfolioUseCase(repo).ExecuteAsync(uid, "csv", default)).Content;
            // The synthetic fixture contains no quoted fields or delimiter characters.
            var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(size + 1, lines.Length);
            decimal total = 0;
            foreach (var line in lines.Skip(1))
            {
                var fields = line.Split(',');
                Assert.Equal(11, fields.Length);
                Assert.Equal("2025-01-01", fields[0]);
                Assert.Equal("TEST3", fields[3]);
                Assert.Equal("10.00", fields[7]);
                total += decimal.Parse(fields[7], System.Globalization.CultureInfo.InvariantCulture);
            }
            Assert.Equal(page.KnownAmountBrl, total);
            Console.WriteLine($"CROSS24 {size} revision={page.Revision} lines={lines.Length} total={total}");
        }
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
        async Task ResumeWithoutClient(FirestorePortfolioRepository worker, string target)
        {
            if (physical)
            {
                var last = (size + 2 + 399) / 400;
                foreach (var stop in new[] { 24, 25, last - 1, last }.Distinct().Where(n => n > 1 && n <= last).Order())
                {
                    await StopWorker(size, stop);
                    var state = await user.Collection("consolidated").Document("revision").GetSnapshotAsync();
                    Assert.Equal(stop, state.GetValue<int>("cursor"));
                    Console.WriteLine($"KILL24 {size} {target} {stop}");
                    if (target == "restored") lastBatch = stop;
                }
            }
            for (int i = 0; i < 12; i++)
            {
                await worker.RunMaintenanceAsync(true, false, Console.WriteLine, default);
                if ((await repo.ResetStatusAsync(uid, id, default))!.Status == target) return;
            }
            Assert.Fail("Recovery did not complete");
        }

        if (autonomous)
        {
            var future = new FirestorePortfolioRepository(db) { Now = () => DateTimeOffset.UtcNow.AddDays(9) };
            await Assert.ThrowsAsync<PortfolioConflictException>(() => future.RestoreAsync(uid, id, default));
            for (var i = 0; i < 20 && (await manifest.GetSnapshotAsync()).Exists; i++)
                await future.RunMaintenanceAsync(true, true, Console.WriteLine, default);
            Assert.False((await manifest.GetSnapshotAsync()).Exists);
            Assert.Empty((await manifest.Collection("parts").GetSnapshotAsync()).Documents);
        }
        Assert.Equal(42, (await other.GetSnapshotAsync()).GetValue<int>("marker"));
    }
}
