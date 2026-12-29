using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The SDK reruns a transaction whose commit is aborted, not one whose read is aborted by a lock.
public class ContendedTransactionTests
{
    // The wire of a database in dispute: every read fails, or only the commit.
    private sealed class Disputed(StatusCode code = StatusCode.Aborted, bool commitOnly = false) : CallInvoker
    {
        internal int Begun, Commits;

        internal FirestoreDb Db => new FirestoreDbBuilder { ProjectId = "demo-disputed", CallInvoker = this }.Build();

        private RpcException Failure => new(new Status(code, "Transaction lock timeout."));

        private object Answer(object request)
        {
            switch (request)
            {
                case BeginTransactionRequest:
                    return new BeginTransactionResponse { Transaction = ByteString.CopyFromUtf8($"tx{++Begun}") };
                case CommitRequest:
                    Commits++;
                    return commitOnly ? throw Failure : new CommitResponse { CommitTime = new() };
                case RollbackRequest:
                    return new Google.Protobuf.WellKnownTypes.Empty();
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request) =>
            new(Task.FromResult((TResponse)Answer(request)), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request) => throw Failure;
        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }

    private static Func<Google.Cloud.Firestore.Transaction, Task<int>> Failing(int failures, StatusCode code, Action called) => _ =>
    {
        called();
        return failures-- > 0 ? throw new RpcException(new Status(code, "Transaction lock timeout.")) : Task.FromResult(7);
    };

    [Fact]
    public async Task AnAbortedReadRunsTheTransactionAgain()
    {
        var calls = 0;
        var client = new Disputed();
        Assert.Equal(7, await client.Db.RunContendedAsync(Failing(2, StatusCode.Aborted, () => calls++), default));
        Assert.Equal((3, 3, 1), (calls, client.Begun, client.Commits));
    }

    [Fact]
    public async Task TheAttemptsAreLimitedAndEndAsUnavailable()
    {
        var calls = 0;
        var client = new Disputed();
        var error = await Assert.ThrowsAsync<FirestoreUnavailableException>(() =>
            client.Db.RunContendedAsync(Failing(9, StatusCode.Aborted, () => calls++), default));
        Assert.Equal(ContendedTransactions.Busy, error.Message);
        Assert.Equal((ContendedTransactions.Attempts, 0), (calls, client.Commits));
    }

    [Fact]
    public async Task AnAbortedCommitIsLeftToTheAttemptsOfTheSdk()
    {
        var calls = 0;
        var client = new Disputed(commitOnly: true);
        await Assert.ThrowsAsync<FirestoreUnavailableException>(() =>
            client.Db.RunContendedAsync(Failing(0, StatusCode.Aborted, () => calls++), default));
        Assert.Equal(Google.Cloud.Firestore.TransactionOptions.Default.MaxAttempts, calls);
        Assert.Equal(calls, client.Commits);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable), InlineData(StatusCode.DeadlineExceeded), InlineData(StatusCode.FailedPrecondition)]
    public async Task OtherFailuresAreNotRepeatedNorTranslated(StatusCode code)
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            new Disputed().Db.RunContendedAsync(Failing(1, code, () => calls++), default));
        Assert.Equal((code, 1), (error.StatusCode, calls));
    }

    [Fact]
    public async Task ACancelledRequestIsNotRepeated()
    {
        var calls = 0;
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAsync<RpcException>(() => new Disputed().Db.RunContendedAsync(
            Failing(1, StatusCode.Aborted, () => { calls++; cancelled.Cancel(); }), cancelled.Token));
        Assert.Equal(1, calls);
    }

    private const string Uid = "synthetic";
    private static readonly PortfolioCoverage Coverage = new(0, null, 0, 0, 0, true, "legacy") { ReadToken = "x" };
    private static readonly PortfolioSnapshot Basis = new(Uid, [], [], [], [], [], new Dictionary<string, double>(), "", null, Coverage);
    private static readonly PortfolioConsolidatedSummary Summary =
        CompreiNoTopo.Domain.Services.PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [], []);
    private static readonly JobLease Lease = new("slot", "run", "compatibility", 0, "token", 1,
        DateTimeOffset.UtcNow.AddHours(1), new HashSet<string>());

    private static JobReservations Jobs(FirestoreDb db) => new(new(db), new ConfigurationBuilder().Build());
    private static FirestorePortfolioRepository Book(FirestoreDb db) => new(db, () => 7);
    private static FirestoreSharedMarketRepository Market(FirestoreDb db) => new(new(db));

    // The first transaction of each operation. The later ones of the long operations are in ContendedEmulatorTests.
    private static readonly Dictionary<string, Func<FirestoreDb, Task>> Operations = new()
    {
        ["complete"] = db => Book(db).ReadCompleteAsync(Uid, default),
        ["opening"] = db => Book(db).ReadOpeningAsync(Uid, default),
        ["recalculation"] = db => Book(db).ReadRecalculationBasisAsync(Uid, null, default),
        ["summary"] = db => Book(db).ReadSummaryAsync(Uid, default),
        ["positions"] = db => Book(db).ReadPositionsAsync(Uid, 1, 50, null, default),
        ["ledger page"] = db => Book(db).ReadPageAsync(Uid, new(2026, 1, 1), new(), null, default),
        ["publish"] = db => Book(db).CommitAsync(Basis, [], null, [], Summary, default),
        ["history"] = db => Book(db).PublishHistoryAsync(Basis, [], Lease.Step("u"), default),
        ["targets"] = db => Book(db).SaveClassTargetsAsync(Uid, [], 0, default),
        ["cancel"] = db => Book(db).CancelOperationAsync(Uid, "op", default),
        ["tax inputs"] = db => Book(db).SaveTaxInputsAsync(Uid, Coverage, TaxInputs.Empty, default),
        ["reset"] = db => Book(db).ResetPortfolioCollectionsAsync(Basis with
        {
            Coverage = Coverage with { ReadToken = new string('A', 64) }
        }, default),
        ["restore"] = db => Book(db).RestoreAsync(Uid, new string('A', 64), default),
        ["layout"] = db => Book(db).ConvertLedgerAsync(Uid, 1, true, true, default),
        ["brapi count"] = db => Market(db).TrySpendBrapiAsync(new(2026, 1, 1), true, 9, 9, default),
        ["dividend window"] = db => Market(db).RestoreDividendWindowAsync("TEST3", "v1", default),
        ["events"] = db => Market(db).PublishOfficialEventsAsync("TEST3", [], null, null, default),
        ["series"] = db => OfficialSeries.Publish(db, "TEST3", "b3", new Dictionary<string, double> { ["2025-05"] = 1 }, DateTimeOffset.UtcNow, default),
        ["flow"] = db => new FirestoreInvestorFlowStore(new(db)).SaveAsync("b3", [], DateTimeOffset.UtcNow, default),
        ["job switch"] = db => Jobs(db).SwitchAsync("worker", "drained", default),
        ["job reserve"] = db => Jobs(db).ReserveAsync("job", "v1", TimeSpan.FromMinutes(1), default),
        ["job finish"] = db => Jobs(db).FinishAsync(Lease, true, "", default),
        ["oauth code"] = db => new FirestoreAccessStore(new(db), TimeProvider.System).ConsumeAsync("code", default)
    };

    public static TheoryData<string> OperationNames => new(Operations.Keys);

    [Theory, MemberData(nameof(OperationNames))]
    public async Task EveryOperationRepeatsAnAbortedReadAndThenReportsUnavailable(string name)
    {
        var client = new Disputed();
        await Assert.ThrowsAsync<FirestoreUnavailableException>(() => Operations[name](client.Db));
        Assert.Equal((ContendedTransactions.Attempts, 0), (client.Begun, client.Commits));
    }

    [Fact]
    public async Task ACacheWriteRepeatsAndStaysSilent()
    {
        var closes = new Disputed();
        await Market(closes.Db).SaveCachedMonthlyClosesAsync("TEST3", new Dictionary<string, double> { ["2025-05"] = 1 }, default);
        var sources = new Disputed();
        await Market(sources.Db).SaveCorporateEventSourcesAsync("TEST3",
            new Dictionary<string, SourceCollection> { ["a"] = new() }, null, default);
        Assert.Equal((ContendedTransactions.Attempts, ContendedTransactions.Attempts), (closes.Begun, sources.Begun));
    }

    [Fact]
    public async Task ExhaustedAttemptsAnswer503WithoutDetails()
    {
        var client = new Disputed();
        using var root = PortfolioOperationTests.Host(Book(client.Db));
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ICodeStore>(new FirestoreAccessStore(new(client.Db), TimeProvider.System))));
        using var http = PortfolioOperationTests.Bearer(host, "user@test.com");
        foreach (var send in new Func<Task<HttpResponseMessage>>[]
        {
            () => http.GetAsync("/api/v1/portfolio/"),
            () => http.GetAsync("/api/v1/portfolio/summary"),
            () => http.PostAsJsonAsync("/api/v1/portfolio/transactions",
                new AddTransactionRequest("2025-01-01", "Negociação", "Compra", "SYN3", "Ações BR", 1, 10, 10))
        })
        {
            using var response = await send();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var body = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
            Assert.Equal(ContendedTransactions.Busy, Assert.Single(body.EnumerateObject()).Value.GetString());
        }

        // Outside the portfolio routes the safe exception handler gives the status. The code was not spent.
        using var token = await http.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = new string('a', 43),
            ["client_id"] = "comprei-no-topo-flutter",
            ["redirect_uri"] = "compreinotopo://auth/callback",
            ["code_verifier"] = new string('b', 43)
        }));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, token.StatusCode);
        Assert.DoesNotContain("lock", await token.Content.ReadAsStringAsync());
        Assert.Equal(0, client.Commits);
    }
}
