using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Configuration;
using Grpc.Net.Client;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed partial class PortfolioReadWorkload
{
    private sealed class StampFailure : Interceptor
    {
        public bool Armed;

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
            AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
        {
            if (Armed && request is BatchGetDocumentsRequest read && read.Transaction.IsEmpty &&
                read.Documents.Any(path => path.EndsWith("/consolidated/revision", StringComparison.Ordinal)))
            {
                Armed = false;
                throw new RpcException(new Status(StatusCode.PermissionDenied, "stamp unavailable"));
            }
            return continuation(request, context);
        }
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public async Task CommandsUseOneVerifiedBookAndNeverPublishAStaleCalculation()
    {
        const string host = "127.0.0.1:18587";
        Assert.Equal(host, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var meter = new Meter();
        using var channel = GrpcChannel.ForAddress("http://" + host);
        var failure = new StampFailure();
        var client = new FirestoreClientBuilder { CallInvoker = channel.Intercept(meter).Intercept(failure) }.Build();
        var db = FirestoreDb.Create("demo-basis-" + Guid.NewGuid().ToString("N")[..9], client);
        FirestorePortfolioRepository Adapter(bool strict, bool disableCommands, bool disableOpenings) =>
            new(new FirestoreDbFactory(db), new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Portfolio:RequireVersionedCommands"] = strict.ToString(),
                    ["Portfolio:DisableCommandCache"] = disableCommands.ToString(),
                    ["Portfolio:DisableOpeningCache"] = disableOpenings.ToString()
                }).Build(), PortfolioReleases.Empty);
        var repo = Adapter(true, false, false);
        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo);
        var delete = new DeleteTransactionUseCase(repo, repo, repo);
        const string uid = "holder-a";
        var user = db.Collection("users").Document(uid);
        var rows = user.Collection("transactions");
        var batch = db.StartBatch();
        for (int i = 0; i < 251; i++)
            batch.Create(rows.Document($"row-{i:D3}"), new
            {
                ownerId = uid,
                date = i == 0 ? "2024-12-31" : "2025-01-02",
                type = "Compra",
                ticker = "TEST3",
                assetClass = "Ações BR",
                quantity = 1,
                unitPrice = 10,
                totalBrl = 10
            });
        await batch.CommitAsync(ct);
        int Transactions() => meter.Collections.GetValueOrDefault("transactions");
        await reconcile.ExecuteAsync(uid, ct);
        var initial = await repo.ReadOpeningAsync(uid, ct);
        Assert.Equal(251, initial.Transactions.Count);
        foreach (var disabled in new[] { Adapter(false, false, false), Adapter(true, true, false), Adapter(true, false, true) })
        {
            await disabled.ReadOpeningAsync(uid, ct);
            var start = Transactions();
            await disabled.ReadRecalculationBasisAsync(uid, null, ct);
            Assert.Equal(251, Transactions() - start);
        }
        var before = Transactions();
        var rec = PortfolioAttempt.Create("refresh", "reconcile", "reconcile", 1);
        var updated = await reconcile.ExecuteAsync(uid, ct, rec);
        Assert.Equal(2, updated.Receipt!.Revision);
        Assert.Equal(251, Transactions() - before);
        var removal = PortfolioAttempt.Create("earliest", "delete", "row-000", 2);
        before = Transactions();
        var result = await delete.ExecuteAsync(uid, "row-000", ct, removal);
        Assert.Equal(3, result.Data!.Receipt!.Revision);
        Assert.Equal(251, Transactions() - before);
        before = Transactions();
        var after = (await repo.ReadOpeningAsync(uid, ct)).RequireComplete(uid).RequireCurrent();
        Assert.Equal(0, Transactions() - before);
        Assert.Equal(250, after.Transactions.Count);
        Assert.DoesNotContain(after.Transactions, t => t.Id == "row-000");
        Assert.Equal(2500, after.ConsolidatedSummary!.TotalInvestedBrl);
        Assert.Equal(250, after.Assets.Single().Quantity);
        var replay = await Assert.ThrowsAsync<OperationReplayException>(() =>
            delete.ExecuteAsync(uid, "row-000", ct, removal));
        Assert.Equal(result.Data.Receipt, replay.Receipt);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => delete.ExecuteAsync(uid, "row-001", ct,
            PortfolioAttempt.Create("earliest", "delete", "row-001", 3)));
        Assert.Equal(before, Transactions());

        // The fiscal/export reader must still visit every row, even after a warm command.
        var full = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal(250, Transactions() - before);
        Assert.Equal(full.Coverage!.ReadToken, after.Coverage!.ReadToken);
        Assert.Equal(full.Transactions.Select(t => t.Id), after.Transactions.Select(t => t.Id));

        // A bypass with the same row count and the same IDs must not issue a receipt.
        await rows.Document("row-250").UpdateAsync("notes", "changed externally", cancellationToken: ct);
        var failed = PortfolioAttempt.Create("conflict", "delete", "row-001", 3);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => delete.ExecuteAsync(uid, "row-001", ct, failed));
        Assert.Null(await repo.FindOperationAsync(uid, failed.Id, ct));
        Assert.True((await rows.Document("row-001").GetSnapshotAsync(ct)).Exists);
        var stale = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal(3, stale.Coverage!.Revision);
        Assert.Equal("pending", stale.Coverage.Status);
        await reconcile.ExecuteAsync(uid, ct, PortfolioAttempt.Create("repair", "reconcile", "reconcile", 3));
        Assert.Equal(4, (await repo.ReadOpeningAsync(uid, ct)).RequireCurrent().Coverage!.Revision);

        // A different replica changes the revision. An old attempt cannot promote its book.
        var other = new FirestorePortfolioRepository(FirestoreDb.Create(db.ProjectId, client));
        await new DeleteTransactionUseCase(other, other, other).ExecuteAsync(uid, "row-002", ct,
            PortfolioAttempt.Create("other", "delete", "row-002", 4));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => reconcile.ExecuteAsync(uid, ct,
            PortfolioAttempt.Create("wrong-revision", "reconcile", "reconcile", 4)));
        var refreshed = await repo.ReadOpeningAsync(uid, ct);
        Assert.Equal(5, refreshed.Coverage!.Revision);
        Assert.Equal(249, refreshed.Transactions.Count);
        Assert.Empty((await repo.ReadOpeningAsync("holder-b", ct)).Transactions);
        // Losing the optional point read cannot mask a committed receipt or
        // associate an earlier snapshot with a publication we did not observe.
        failure.Armed = true;
        var acknowledged = await reconcile.ExecuteAsync(uid, ct,
            PortfolioAttempt.Create("lost-stamp", "reconcile", "reconcile", 5));
        Assert.False(failure.Armed);
        Assert.Equal(6, acknowledged.Receipt!.Revision);
        Assert.Equal(acknowledged.Receipt, await repo.FindOperationAsync(uid, "lost-stamp", ct));
        before = Transactions();
        await repo.ReadOpeningAsync(uid, ct);
        Assert.Equal(249, Transactions() - before);

        await rows.Document("row-249").UpdateAsync("ownerId", "holder-b", cancellationToken: ct);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => reconcile.ExecuteAsync(uid, ct,
            PortfolioAttempt.Create("foreign", "reconcile", "reconcile", 6)));
        Assert.Null(await repo.FindOperationAsync(uid, "foreign", ct));
    }
}
