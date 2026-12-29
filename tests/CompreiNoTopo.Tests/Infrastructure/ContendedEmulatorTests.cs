using System.Net;
using System.Net.Http.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class ContendedEmulatorTests
{
    // Counts the transactions and, on demand, aborts one read of every other transaction before it is sent.
    private sealed class Wire : Interceptor
    {
        private readonly Dictionary<ByteString, (bool Doomed, int Reads)> seen = [];
        internal int AbortAt, Begun, Aborted;
        internal Action<int>? OnBegin;

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context, AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is BeginTransactionRequest)
            {
                var begun = Interlocked.Increment(ref Begun);
                OnBegin?.Invoke(begun);
            }
            return continuation(request, Owner(context));
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context, AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
        {
            var id = request switch { BatchGetDocumentsRequest b => b.Transaction, RunQueryRequest q => q.Transaction, _ => null };
            if (AbortAt > 0 && id is { IsEmpty: false })
                lock (seen)
                {
                    var (doomed, reads) = seen.GetValueOrDefault(id, (seen.Count == 0 || !seen.Last().Value.Doomed, 0));
                    seen[id] = (doomed, ++reads);
                    if (doomed && reads == AbortAt)
                    {
                        Aborted++;
                        throw new RpcException(new Status(StatusCode.Aborted, "Transaction lock timeout."));
                    }
                }
            return continuation(request, Owner(context));
        }

        private static ClientInterceptorContext<TRequest, TResponse> Owner<TRequest, TResponse>(
            ClientInterceptorContext<TRequest, TResponse> context) where TRequest : class where TResponse : class
        {
            var headers = new Metadata();
            foreach (var header in context.Options.Headers ?? []) headers.Add(header);
            headers.Add("authorization", "Bearer owner");
            return new(context.Method, context.Host, context.Options.WithHeaders(headers));
        }
    }

    private static (FirestoreDb Plain, FirestoreDb Watched) Databases(Wire wire)
    {
        const string address = "127.0.0.1:18582";
        Assert.Equal(address, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var project = "demo-contended-" + Guid.NewGuid().ToString("N")[..10];
        return (new FirestoreDbBuilder { ProjectId = project, EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build(),
            new FirestoreDbBuilder { ProjectId = project, CallInvoker = GrpcChannel.ForAddress("http://" + address).Intercept(wire) }.Build());
    }

    // A real dispute. The emulator gives a request two seconds to get all its locks. Each writer holds one
    // row while it waits for a document that an open transaction keeps locked, so the read of the book
    // waits for one row after another and runs out of time. The dispute ends when the service opens
    // another transaction. Without the repetition there is none, and the answer is 500.
    [Trait("Category", "Integration"), Trait("Suite", "Identity")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ACommandSurvivesAReadAbortedByTheEmulator()
    {
        const string owner = "user@test.com";
        var wire = new Wire();
        var (db, watched) = Databases(wire);
        var plain = new FirestorePortfolioRepository(db);
        var buy = new AddTransactionRequest("2025-01-01", "Negociação", "Compra", "SYN3", "Ações BR", 1, 10, 10);
        for (var i = 0; i < 3; i++)
            Assert.True((await new AddTransactionUseCase(plain, plain, plain).ExecuteAsync(owner, buy, default)).Ok);
        var rows = (await db.Collection($"users/{owner}/transactions").OrderBy(FieldPath.DocumentId).GetSnapshotAsync()).Documents;
        var last = db.Document("zlocks/last");
        using var host = PortfolioOperationTests.Host(new FirestorePortfolioRepository(watched));
        using var http = PortfolioOperationTests.Bearer(host, owner);
        (await http.GetAsync("/api/v1/portfolio/operations/absent")).Dispose();

        using var dispute = new CancellationTokenSource();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = db.RunTransactionAsync(async tx =>
        {
            await tx.GetSnapshotAsync(last);
            held.TrySetResult();
            await release.Task;
        });
        await held.Task;
        // The value is the one already stored. No writer commits before the end of the dispute anyway.
        async Task Write(DocumentReference row, int delay)
        {
            await Task.Delay(delay);
            while (!dispute.IsCancellationRequested)
                try { await db.StartBatch().Update(row, "ownerId", owner).Set(last, new { x = 1 }).CommitAsync(); }
                catch (RpcException e) when (e.StatusCode == StatusCode.Aborted) { }
        }
        var writers = rows.Select((row, i) => Write(row.Reference, i * 1300 % 2000)).ToList();
        await Task.Delay(1800);

        // The command opens one transaction to read the book and one to publish.
        var opened = wire.Begun;
        wire.OnBegin = begun => { if (begun == opened + 2) dispute.Cancel(); };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/portfolio/transactions") { Content = JsonContent.Create(buy) };
        request.Headers.Add("Idempotency-Key", "disputed");
        request.Headers.Add("X-Expected-Revision", "3");
        HttpStatusCode status;
        try
        {
            using var response = await http.SendAsync(request);
            status = response.StatusCode;
        }
        finally
        {
            await dispute.CancelAsync();
            await Task.WhenAll(writers);
            release.TrySetResult();
            await holder;
        }

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.True(wire.Begun - opened > 2, "The emulator aborted no read.");
        var book = await plain.ReadCompleteAsync(owner, default);
        Assert.Equal(4, book.Coverage!.Revision);
        Assert.Equal(4, book.Transactions.Count);
    }

    // Every other transaction of the long operations is aborted, at its first or at its second read. With the
    // first read, each step is aborted once and then repeated.
    [Trait("Category", "Integration"), Trait("Suite", "Identity")]
    [IntegrationTheory("TEST_OPERATIONS")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARepeatedTransactionLeavesTheSameResult(int read)
    {
        const string uid = "owner";
        var wire = new Wire();
        var (db, watched) = Databases(wire);
        var user = db.Collection("users").Document(uid);
        var plain = new FirestorePortfolioRepository(db, () => 7);
        for (var i = 0; i < 3; i++)
            Assert.True((await new AddTransactionUseCase(plain, plain, plain).ExecuteAsync(uid,
                new($"2025-01-0{i + 1}", "Negociação", "Compra", "TEST3", "Ações BR", 1, 10, 10), default)).Ok);
        var before = (await plain.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.Equal(3, before.Coverage!.Revision);

        wire.AbortAt = read;
        var now = DateTimeOffset.UtcNow;
        var repo = new FirestorePortfolioRepository(watched, () => 7) { Now = () => now };
        var backup = before.Coverage.ResetPreview!;
        await repo.ResetPortfolioCollectionsAsync(before, default);
        Assert.Equal(4, (await repo.ReadCompleteAsync(uid, default)).Coverage!.Revision);
        Assert.Equal("restored", (await repo.RestoreAsync(uid, backup, default)).Status);
        Assert.True((await repo.ConvertLedgerAsync(uid, 5, true, true, default)).Applied);
        Assert.True((await repo.ConvertLedgerAsync(uid, 5, false, true, default)).Applied);
        var after = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        Assert.Equal(5, after.Coverage!.Revision);
        Assert.Equal(before.Transactions.OrderBy(t => t.Id), after.Transactions.OrderBy(t => t.Id));

        await repo.SaveTaxInputsAsync(uid, after.Coverage, TaxInputs.Empty, default);
        Assert.Equal(1, (await plain.ReadTaxInputsAsync(uid, after.Coverage.ImportEpoch, default)).Version);
        Assert.Equal(1, (await repo.SaveClassTargetsAsync(uid, [], 0, default)).TargetRevision);

        var factory = new FirestoreDbFactory(watched);
        var jobs = new JobReservations(factory, new ConfigurationBuilder().Build());
        var lease = await jobs.ReserveAsync("contended", "v1", TimeSpan.FromMinutes(2), default);
        Assert.Equal(1, lease.Attempt);
        var table = db.Document("marketFundamentals/table");
        await JobDocuments.SaveAsync(await watched.Document("marketFundamentals/table").GetSnapshotAsync(),
            new() { ["count"] = 1 }, lease.Step("table"), default);
        Assert.Equal(1, (await table.GetSnapshotAsync()).GetValue<int>("count"));
        Assert.Equal(1, await OfficialSeries.Publish(watched, "TEST3", "b3", new Dictionary<string, double> { ["2025-05"] = 1 },
            DateTimeOffset.UtcNow, default, lease.Step("series")));
        Assert.Single((await db.Collection("market/shared/monthlyCloses/TEST3/seriesRevisions").GetSnapshotAsync()).Documents);
        after = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        await repo.PublishHistoryAsync(after, [new("2025-01", "Jan", 30, 30)], lease.Step("history"), default);
        Assert.Single((await repo.ReadCompleteAsync(uid, default)).RequireCurrent().ConsolidatedSummary!.MonthlyHistory);

        // The first pass removes the parts of the expired copy, and the second removes the copy.
        now = now.AddDays(8);
        foreach (var expected in new[] { "purging parts=1", "purged" })
        {
            var messages = new List<string>();
            await repo.RunMaintenanceAsync(true, true, messages.Add, default);
            Assert.Contains(expected, messages);
        }
        await repo.RunReservedMaintenanceAsync(lease, true, true, _ => { }, default);
        await jobs.FinishAsync(lease, true, "ok", default);
        Assert.Equal("completed", (await db.Collection("jobRuns").Document(lease.Run).GetSnapshotAsync()).GetValue<string>("status"));

        // Counters and single-use codes move once.
        var market = new FirestoreSharedMarketRepository(factory);
        Assert.True(await market.TrySpendBrapiAsync(new(2026, 1, 1), true, 2, 2, default));
        Assert.Equal(1, (await db.Document("market/shared/usage/brapi").GetSnapshotAsync()).GetValue<int>("sent"));
        var codes = new FirestoreAccessStore(factory, TimeProvider.System);
        await codes.SaveAsync("code", new PendingAuthCode("c", "r", "h", "s", uid, "user@test.com", "n", 0, DateTimeOffset.UtcNow.AddMinutes(2)), default);
        Assert.NotNull(await codes.ConsumeAsync("code", default));
        Assert.Null(await codes.ConsumeAsync("code", default));
        Assert.True(wire.Aborted >= 10, $"Only {wire.Aborted} transactions were aborted.");
        Console.WriteLine($"Contended read {read}: {wire.Aborted} aborted of {wire.Begun} transactions");
    }
}
