using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed partial class PortfolioReadWorkload
{
    [Trait("Category", "Integration"), Trait("Suite", "Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PhysicalBlocks() => MeasurePortfolio(combine: true, projected: true, paged: true, blocks: true);

    [Trait("Category", "Integration"), Trait("Suite", "Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PhysicalBlocksWithVerifiedCommands() =>
        MeasurePortfolio(combine: true, projected: true, paged: true, blocks: true, commands: true);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public async Task BlocksPreservePageBoundariesReceiptsAndOwnerChecks()
    {
        const string host = "127.0.0.1:18587";
        Assert.Equal(host, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        using var channel = GrpcChannel.ForAddress("http://" + host);
        var meter = new Meter();
        var client = new FirestoreClientBuilder { CallInvoker = channel.Intercept(meter) }.Build();
        var db = FirestoreDb.Create("demo-blocks-" + Guid.NewGuid().ToString("N")[..9], client);
        var layout = new DailyBlocks();
        var repo = new FirestorePortfolioRepository(db, blocks: layout, reuseCommandReads: true);
        var ledger = new QueryLedgerHandler(new LedgerReader(repo, repo), new NoMarket(), new FixtureClock());
        const string uid = "synthetic";
        var user = db.Collection("users").Document(uid);
        var collection = user.Collection("transactions");
        await layout.SeedAsync(user, 113, n => n < 37 ? "2025-01-01" : "2025-01-02", ct);
        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo);
        await reconcile.ExecuteAsync(uid, ct);
        var first = await ledger.ExecuteAsync(uid, new(), null, null, ct);
        var second = await ledger.ExecuteAsync(uid, new(), first.NextCursor, null, ct);
        var last = await ledger.ExecuteAsync(uid, new(), second.NextCursor, null, ct);
        Assert.All(new[] { first, second, last }, p => Assert.StartsWith("p1.", p.QueryId));
        Assert.Null(last.NextCursor);
        Assert.Equal(Enumerable.Range(37, 76).Concat(Enumerable.Range(0, 37)).Select(n => $"t{n:D6}"),
            first.Rows.Concat(second.Rows).Concat(last.Rows).Select(r => r.Id));

        var initial = (await repo.ReadOpeningAsync(uid, ct)).RequireCurrent();
        Assert.Equal(113, initial.Transactions.Count);
        var scanned = meter.TransactionRows;
        await reconcile.ExecuteAsync(uid, ct);
        Assert.Equal(113, meter.TransactionRows - scanned);
        scanned = meter.TransactionRows;
        var delete = new DeleteTransactionUseCase(repo, repo, repo);
        var operation = PortfolioAttempt.Create("middle", "delete", "t000040", 2);
        var result = await delete.ExecuteAsync(uid, "t000040", ct, operation);
        var replay = await Assert.ThrowsAsync<OperationReplayException>(() =>
            delete.ExecuteAsync(uid, "t000040", ct, operation));
        Assert.Equal(result.Data!.Receipt, replay.Receipt);
        Assert.Equal(113, meter.TransactionRows - scanned);
        scanned = meter.TransactionRows;
        var before = (await repo.ReadOpeningAsync(uid, ct)).RequireCurrent();
        // A partial block was changed. Re-reading the actual snapshot is mandatory.
        Assert.Equal(112, meter.TransactionRows - scanned);
        Assert.Equal(1120, before.ConsolidatedSummary!.TotalInvestedBrl);
        Assert.Equal(Enumerable.Range(0, 113).Where(n => n != 40).Select(n => $"t{n:D6}"),
            before.Transactions.Select(t => t.Id));

        // An edit within a block leaves both counts unchanged.
        var block = collection.Document("t000015");
        await block.UpdateAsync("rows.t000004.notes", "external", cancellationToken: ct);
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            repo.CommitAsync(before, [], null, before.Assets, before.ConsolidatedSummary, ct));
        var pending = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal("pending", pending.Coverage!.Status);
        Assert.Equal("external", pending.Transactions.Single(t => t.Id == "t000004").Notes);
        Assert.Equal(3, pending.Coverage.Revision);
        await block.UpdateAsync("rows.t000004.ownerId", "other", cancellationToken: ct);
        var attempt = PortfolioAttempt.Create("foreign", "reconcile", "reconcile", 3);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => reconcile.ExecuteAsync(uid, ct, attempt));
        Assert.Null(await repo.FindOperationAsync(uid, attempt.Id, ct));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, ct));
    }
}
