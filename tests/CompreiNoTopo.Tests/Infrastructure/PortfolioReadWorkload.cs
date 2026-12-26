using System.Diagnostics;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Domain.Services;
using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Mede mensagens efetivas do SDK no emulador. Não infere faturamento por consulta.
public sealed class PortfolioReadWorkload
{
    private sealed class Tap<T>(IAsyncStreamReader<T> source, Action<T> count) : IAsyncStreamReader<T>
    {
        public T Current => source.Current;
        public async Task<bool> MoveNext(CancellationToken ct)
        {
            if (!await source.MoveNext(ct)) return false;
            count(source.Current);
            return true;
        }
    }

    private sealed class Meter : Interceptor
    {
        public int Documents, Missing, Queries, Writes;
        public long Bytes;
        public readonly Dictionary<string,int> Collections = [];
        private void Observe(object? response)
        {
            var doc = response switch
            {
                RunQueryResponse q => q.Document,
                BatchGetDocumentsResponse point => point.Found,
                _ => null
            };
            if (response is BatchGetDocumentsResponse { Missing.Length: > 0 }) Missing++;
            if (doc == null) return;
            var name = doc.Name.Split('/')[^2];
            Collections[name] = Collections.GetValueOrDefault(name) + 1;
            Documents++;
            Bytes += doc.CalculateSize();
        }
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest,TResponse>(
            TRequest request, ClientInterceptorContext<TRequest,TResponse> context,
            AsyncServerStreamingCallContinuation<TRequest,TResponse> continuation)
        {
            if (request is RunQueryRequest) Queries++;
            var call = continuation(request, context);
            return new(new Tap<TResponse>(call.ResponseStream, x => Observe(x)), call.ResponseHeadersAsync,
                call.GetStatus, call.GetTrailers, call.Dispose);
        }
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest,TResponse>(TRequest request,
            ClientInterceptorContext<TRequest,TResponse> context, AsyncUnaryCallContinuation<TRequest,TResponse> continuation)
        {
            if (request is CommitRequest commit) Writes += commit.Writes.Count;
            return continuation(request, context);
        }
    }

    private sealed record Sample(string Action, int Reads, int Misses, int Pages, long Bytes, int Writes, double Ms);

    [Trait("Category","Integration"), Trait("Suite","Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task ReferencePortfolio() => MeasurePortfolio(combine: false);

    [Trait("Category","Integration"), Trait("Suite","Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PortfolioWithIncomeEvidence() => MeasurePortfolio(combine: true);

    [Trait("Category","Integration"), Trait("Suite","Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PortfolioOpening() => MeasurePortfolio(combine: true, projected: true);

    private static async Task MeasurePortfolio(bool combine, bool projected = false)
    {
        const string host = "127.0.0.1:18581";
        Assert.Equal(host, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        var meter = new Meter();
        using var channel = GrpcChannel.ForAddress("http://" + host);
        var client = new FirestoreClientBuilder { CallInvoker = channel.Intercept(meter) }.Build();
        var db = FirestoreDb.Create("demo-e01-" + Guid.NewGuid().ToString("N")[..10], client);
        var user = db.Collection("users").Document("synthetic");
        var uid = user.Id;
        var repo = new FirestorePortfolioRepository(db);
        var get = new GetPortfolioUseCase(repo, overview: repo);
        var pure = new List<object>();
        var close = new DateOnly(2026,12,26);
        var archive = new InstrumentRelease("fixture", close, [], [], [], [], []);
        var projection = new ProjectIncomeEvidence(() => archive,
            _ => Task.FromResult<IReadOnlyDictionary<DateOnly, double>>(new Dictionary<DateOnly, double>()),
            TimeProvider.System);
        var samples = new List<Sample>();
        var sizes = new List<object>();
        async Task Seed(DocumentReference owner, int from, int to)
        {
            foreach (var chunk in Enumerable.Range(from, to-from).Chunk(400))
            {
                var batch = db.StartBatch();
                foreach (int n in chunk)
                    batch.Create(owner.Collection("transactions").Document($"t{n:D6}"), new
                    {
                        ownerId = owner.Id, date = "2025-01-02", type = "Compra",
                        ticker = "TEST3", assetClass = "Ações BR", quantity = 1, unitPrice = 10, totalBrl = 10
                    });
                await batch.CommitAsync(ct);
            }
        }

        async Task Measure(string action, Func<Task> execute)
        {
            var (docs, missing, pages, bytes, writes) = (meter.Documents,meter.Missing,meter.Queries,meter.Bytes,meter.Writes);
            var start = Stopwatch.GetTimestamp();
            await execute();
            samples.Add(new(action,meter.Documents-docs,meter.Missing-missing,meter.Queries-pages,
                meter.Bytes-bytes,meter.Writes-writes,Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        }

        // Test the two on-disk layouts using the same validated book and revision.
        // These extra reads and writes never contribute to the reference load.
        async Task CheckLayouts(DocumentReference owner,int n)
        {
            var initial = meter.Documents;
            var snapshot = await get.ExecuteAsync(owner.Id,ct);
            Assert.Equal(n,snapshot.Transactions.Count);
            Assert.Equal(n*10d,snapshot.ConsolidatedSummary?.TotalInvestedBrl ?? 0);
            int legacy = meter.Documents-initial;
            var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(snapshot.Transactions,snapshot.Assets,close);
            await repo.CommitAsync(snapshot,[],null,snapshot.Assets,summary,ct);
            var docs = owner.Collection("consolidated");
            var state = await docs.Document("revision").GetSnapshotAsync(ct);
            var main = await docs.Document("summary").GetSnapshotAsync(ct);
            var history = await docs.Document("returns").GetSnapshotAsync(ct);
            Assert.True(history.Exists);
            var secondary = FirestoreDb.Create(db.ProjectId,client);
            var reader = new GetPortfolioUseCase(new FirestorePortfolioRepository(secondary));
            var start = meter.Documents;
            var separate = await reader.ExecuteAsync(owner.Id,ct);
            int separateReads = meter.Documents-start;
            var separateSummary = 0;
            if (projected)
            {
                start = meter.Documents;
                var view = await new QueryPortfolioOverview(repo).SummaryAsync(owner.Id, ct);
                separateSummary = meter.Documents - start;
                Assert.Equal(3, separateSummary);
                Assert.Equal(n, view.TransactionCount);
                Assert.Equal(separate.Coverage!.Revision, view.Revision);
                Assert.Equal(n*10d, view.TotalInvestedBrl);
            }
            var joined = main.ToDictionary();
            joined.Remove("separateReturns");
            joined["returnsV1"] = history.GetValue<object>("returnsV1");
            var batch = db.StartBatch();
            batch.Set(main.Reference,joined);
            // A no-op Set can keep the previous update time. Real publications stamp both documents.
            batch.Update(state.Reference,"updatedAt",FieldValue.ServerTimestamp);
            batch.Delete(history.Reference);
            await batch.CommitAsync(ct);
            start = meter.Documents;
            var embedded = await get.ExecuteAsync(owner.Id,ct);
            int embeddedReads = meter.Documents-start;
            Assert.Equal(n,embedded.Transactions.Count);
            Assert.Equal("current",embedded.Coverage!.Status);
            Assert.Equal(separate.Coverage!.Revision,embedded.Coverage.Revision);
            Assert.Equal(summary.Returns!.Revision,separate.ConsolidatedSummary!.Returns!.Revision);
            Assert.Equal(summary.Returns.Revision,embedded.ConsolidatedSummary!.Returns!.Revision);
            Assert.Equal(n*10d,embedded.ConsolidatedSummary.TotalInvestedBrl);
            Assert.Equal(n*10d,separate.ConsolidatedSummary.TotalInvestedBrl);
            sizes.Add(new { n, legacy, embeddedReads, separateReads });
            if (projected)
            {
                start = meter.Documents;
                var view = await new QueryPortfolioOverview(repo).SummaryAsync(owner.Id, ct);
                var embeddedSummary = meter.Documents - start;
                Assert.Equal(2, embeddedSummary);
                Assert.Equal(n, view.TransactionCount);
                Assert.Equal(embedded.Assets.Count, view.AssetCount);
                Assert.Equal(embedded.Coverage.Revision, view.Revision);
                Assert.Equal(n*10d, view.TotalInvestedBrl);
                Assert.Equal(embedded.ConsolidatedSummary.TotalBalanceBrl, view.TotalBalanceBrl);
                pure.Add(new { n, embeddedSummary, separateSummary });
            }
        }

        await Seed(user,0,1725);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid,ct);
        meter.Collections.Clear();
        int count = 1725;
        for (int i=0;i<49;i++)
        {
            CompreiNoTopo.Domain.Entities.PortfolioSnapshot? opened = null;
            await Measure("portfolio", async () =>
            {
                var snapshot = await get.ExecuteAsync(uid,ct, includeAlerts: true, useProjection: projected);
                opened = snapshot;
                Assert.Equal(i / 12 * 2 + 1, snapshot.Coverage!.Revision);
                Assert.Equal(snapshot.Coverage.Revision, snapshot.Coverage.ProjectionRevision);
                Assert.Equal(count, snapshot.Assets.Single().Quantity);
                Assert.Equal(count, snapshot.Transactions.Select(t => t.Id).Distinct().Count());
                Assert.Equal(count,snapshot.Transactions.Count);
                Assert.Equal(count*10d,snapshot.ConsolidatedSummary!.TotalInvestedBrl);
            });
            if (i%3==0 && i<42) await Measure("income-evidence", async () =>
            {
                if (!combine)
                {
                    var snapshot = await get.ExecuteAsync(uid,ct);
                    Assert.Empty(archive.Project(snapshot.Transactions,close));
                    return;
                }
                var evidence = await projection.OptionalAsync(opened!, ct);
                Assert.NotNull(evidence);
                Assert.True(evidence.ManagementOnly);
                Assert.Equal(opened!.Coverage!.Revision, evidence.Revision);
                Assert.Empty(evidence.Evidence);
                Assert.Empty(evidence.Contributions);
            });
            if (i%4==0 && i<=40) await Measure("tax-report", async () =>
            {
                var data = await repo.ReadCompleteAsync(uid,ct);
                var inputs = await repo.ReadTaxInputsAsync(uid,data.RequireComplete(uid).Coverage!.ImportEpoch,ct);
                Assert.Equal(2025, TaxReport.Build(data,uid,2025,close,inputs).Year);
            });
            if (i is 10 or 38) await Measure("ledger", async () =>
            {
                var data = await repo.ReadCompleteAsync(uid,ct);
                Assert.Equal(count, LedgerQuery.Build(data,uid,close,new()).KnownCount);
            });
            if (i%12==11)
            {
                await Measure("reconcile", async () => await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid,ct));
                await Measure("delete", async () =>
                {
                    var result = await new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync(uid,$"t{--count:D6}",ct);
                    Assert.True(result.Found);
                });
            }
        }
        await Measure("maintenance", () => repo.RunMaintenanceAsync(true,false,AssertDiagnostic,ct));
        await Measure("fundamentals-positions", async () =>
        {
            var positions = await user.Collection("assets").Select("ownerId","quantity","ticker","assetClass").GetSnapshotAsync(ct);
            Assert.Single(positions.Documents);
        });
        Assert.Equal(86,samples.Count);
        Assert.Equal(1721,count);
        Assert.True(samples.Sum(s=>s.Reads)>0);
        var collections = new Dictionary<string,int>(meter.Collections);
        if (combine)
        {
            var evidence = samples.Where(s => s.Action == "income-evidence").ToList();
            Assert.Equal(14, evidence.Count);
            Assert.All(evidence, sample => Assert.Equal((0,0,0,0), (sample.Reads, sample.Misses, sample.Pages, sample.Writes)));
        }
        foreach (int size in new[] {0,1,249,250,251,1725,20000})
        {
            var owner = db.Collection("users").Document($"case-{size}");
            await Seed(owner,0,size);
            await CheckLayouts(owner,size);
        }
        var replicas = new List<int>();
        if (projected)
        {
            // Cold and warm reads on two replicas are isolated from the denominator.
            var first = new FirestorePortfolioRepository(db);
            var second = new FirestorePortfolioRepository(FirestoreDb.Create(db.ProjectId,client));
            foreach (var adapter in new[] { first, second, first, second })
            {
                var start = meter.Documents;
                var snapshot = await adapter.ReadOpeningAsync(uid, ct);
                replicas.Add(meter.Documents - start);
                Assert.Equal(count, snapshot.RequireComplete(uid).RequireCurrent().Transactions.Count);
                Assert.Equal(count*10d, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
            }
            Assert.Equal(new[] { count+4, count+4, 4, 4 }, replicas);
        }
        var grouped = samples.GroupBy(s=>s.Action).Select(g =>
        {
            var sorted = g.Select(x=>x.Ms).Order().ToArray();
            double P(double p) => Math.Round(sorted[(int)Math.Ceiling(p*sorted.Length)-1],2);
            return new { action=g.Key, calls=g.Count(), reads=g.Sum(x=>x.Reads), misses=g.Sum(x=>x.Misses),
                pages=g.Sum(x=>x.Pages), bytes=g.Sum(x=>x.Bytes), writes=g.Sum(x=>x.Writes), p50=P(.50), p95=P(.95) };
        });
        var report = new { scenario=projected ? "portfolio-e06-opening" : combine ? "portfolio-e06-inclusion" : "portfolio-v1", close, sizes, pure, replicas, documents=samples.Sum(s=>s.Reads),
            collections, grouped, samples };
        var path = Environment.GetEnvironmentVariable("E01_REPORT")!;
        if (combine) path = Path.Combine(Path.GetDirectoryName(path)!,
            projected ? "workload-opening.json" : "workload-inclusion.json");
        await File.WriteAllTextAsync(path,
            JsonSerializer.Serialize(report,new JsonSerializerOptions { WriteIndented=true }),ct);

        static void AssertDiagnostic(string message) => Assert.DoesNotContain("isolated",message);
    }
}
