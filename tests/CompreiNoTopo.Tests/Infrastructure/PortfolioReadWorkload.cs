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
public sealed partial class PortfolioReadWorkload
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

    private sealed class Meter(IndexAudit? audit = null) : Interceptor
    {
        public int Documents, Missing, Queries, Writes;
        public long Bytes, IndexBytes, WriteBytes;
        private readonly Dictionary<Google.Protobuf.ByteString, int> rowsByTransaction = [];
        public int CommittedRows, TransactionRows, LargestBlock;
        private static int LogicalRows(Document row) =>
            row.Fields.TryGetValue("rows", out var map) ? map.MapValue.Fields.Count : 1;
        public readonly List<object> DateQueries = [];
        public readonly Dictionary<string, int> Collections = [];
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
            if (name == "transactions")
            {
                TransactionRows += LogicalRows(doc);
                if (doc.Fields.ContainsKey("rows")) LargestBlock = Math.Max(LargestBlock, doc.CalculateSize());
            }
            Documents++;
            Bytes += doc.CalculateSize();
        }
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
            AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is RunQueryRequest run)
            {
                Queries++;
                var query = run.StructuredQuery;
                if (query.OrderBy.Any(o => o.Field.FieldPath == "date"))
                {
                    Assert.Equal(0, query.Offset);
                    Assert.InRange(query.Limit!.Value, 1, 201);
                    DateQueries.Add(new
                    {
                        fields = query.OrderBy.Select(o => o.Field.FieldPath).ToArray(),
                        directions = query.OrderBy.Select(o => o.Direction.ToString()).ToArray(),
                        query.Limit,
                        query.Offset,
                        resumed = query.StartAt != null
                    });
                }
            }
            var trace = audit?.Start(request);
            var call = continuation(request, context);
            return new(new Tap<TResponse>(call.ResponseStream, x =>
            {
                audit?.Count(trace, x);
                Observe(x);
                if (request is RunQueryRequest query && !query.Transaction.IsEmpty &&
                    x is RunQueryResponse { Document: { } row } && row.Name.Split('/')[^2] == "transactions")
                    rowsByTransaction[query.Transaction] = rowsByTransaction.GetValueOrDefault(query.Transaction) + LogicalRows(row);
            }), call.ResponseHeadersAsync,
                call.GetStatus, call.GetTrailers, call.Dispose);
        }
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context, AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is CommitRequest commit)
            {
                if (commit.Writes.Count > 0 && !commit.Transaction.IsEmpty)
                    CommittedRows += rowsByTransaction.GetValueOrDefault(commit.Transaction);
                audit?.Commit(commit);
                Writes += commit.Writes.Count;
                WriteBytes += commit.Writes.Sum(write => (long)write.CalculateSize());
                foreach (var write in commit.Writes)
                    if (write.Update?.Fields.TryGetValue("ledgerDaysV1", out var value) == true)
                        IndexBytes += System.Text.Encoding.UTF8.GetByteCount(value.StringValue);
            }
            return continuation(request, context);
        }
    }

    private sealed record Sample(string Action, int Reads, int Misses, int Pages, long Bytes, int Writes, double Ms);

    [Trait("Category", "Integration"), Trait("Suite", "Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task ReferencePortfolio() => MeasurePortfolio(combine: false);

    [Trait("Category", "Integration"), Trait("Suite", "Workload"), Trait("Part", "1")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PortfolioWithIncomeEvidence() => MeasurePortfolio(combine: true);

    [Trait("Category", "Integration"), Trait("Suite", "Workload"), Trait("Part", "3")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PortfolioOpening() => MeasurePortfolio(combine: true, projected: true);

    [Trait("Category", "Integration"), Trait("Suite", "Workload")]
    [IntegrationFact("E01_REPORT", null)]
    public Task PagedLedger() => MeasurePortfolio(combine: true, projected: true, paged: true);

    [Trait("Category", "Integration"), Trait("Suite", "Workload"), Trait("Part", "3")]
    [IntegrationFact("E01_REPORT", null)]
    public Task VerifiedCommands() => MeasurePortfolio(combine: true, projected: true, paged: true, commands: true);

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class NoMarket : IMarketEvidenceReader
    {
        public Task<ConsolidationMarketContext> ReadMarketAsync(CompreiNoTopo.Domain.Entities.PortfolioSnapshot data,
            CancellationToken ct, DateOnly? since = null, bool prices = false) => throw new InvalidOperationException("Movimentos não consultam o mercado.");
    }

    private static async Task MeasurePortfolio(bool combine, bool projected = false, bool paged = false, bool commands = false,
        bool blocks = false, Distribution? distribution = null, bool optimized = false, IndexAudit? audit = null)
    {
        var host = audit != null ? "127.0.0.1:18590" : distribution == null ? "127.0.0.1:18581" : "127.0.0.1:18588";
        int initialCount = distribution?.Dates.Length ?? 1725;
        Assert.Equal(host, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        var meter = new Meter(audit);
        using var channel = GrpcChannel.ForAddress("http://" + host);
        var client = new FirestoreClientBuilder { CallInvoker = channel.Intercept(meter) }.Build();
        var db = FirestoreDb.Create("demo-e01-" + Guid.NewGuid().ToString("N")[..10], client);
        var user = db.Collection("users").Document("synthetic");
        var uid = user.Id;
        if (audit != null)
        {
            Assert.StartsWith("demo-e01-", db.ProjectId);
            audit.Root = $"projects/{db.ProjectId}/databases/(default)/documents";
        }
        var layout = blocks ? new DailyBlocks(optimized) : null;
        // Exercise the actual adapter on a converted individual book. Keep
        // the original trace fixture for the pinned offline index audit.
        var adopt = optimized && audit == null;
        var runtime = adopt ? null : layout;
        var repo = new FirestorePortfolioRepository(db, ledgerPaging: paged, reuseCommandReads: commands, blocks: runtime);
        var fiscalRows = new List<int>();
        var fiscal = new List<object>();
        var verifiedRows = new List<int>();
        var ledger = new QueryLedgerHandler(new LedgerReader(repo, repo), new NoMarket(), new FixtureClock());
        var ledgerSizes = new List<object>();
        var get = new GetPortfolioUseCase(repo, overview: repo);
        var pure = new List<object>();
        var close = new DateOnly(2026, 12, 26);
        var archive = new InstrumentRelease("fixture", close, [], [], [], [], []);
        var projection = new ProjectIncomeEvidence(() => archive,
            _ => Task.FromResult<IReadOnlyDictionary<DateOnly, double>>(new Dictionary<DateOnly, double>()),
            TimeProvider.System);
        var samples = new List<Sample>();
        var sizes = new List<object>();
        object SampleRow(int n) => new
        {
            ownerId = uid,
            date = distribution!.Dates[n],
            type = "Compra",
            ticker = "TEST3",
            assetClass = "Ações BR",
            quantity = 1,
            unitPrice = 10,
            totalBrl = 10,
            notes = new string('x', distribution.Padding(n))
        };

        async Task Seed(DocumentReference owner, int from, int to)
        {
            foreach (var chunk in Enumerable.Range(from, to - from).Chunk(400))
            {
                var batch = db.StartBatch();
                foreach (int n in chunk)
                    batch.Create(owner.Collection("transactions").Document($"t{n:D6}"), distribution != null ? SampleRow(n) : new
                    {
                        ownerId = owner.Id,
                        date = "2025-01-02",
                        type = "Compra",
                        ticker = "TEST3",
                        assetClass = "Ações BR",
                        quantity = 1,
                        unitPrice = 10,
                        totalBrl = 10
                    });
                await batch.CommitAsync(ct);
            }
        }

        async Task Measure(string action, Func<Task> execute)
        {
            var (docs, missing, pages, bytes, writes) = (meter.Documents, meter.Missing, meter.Queries, meter.Bytes, meter.Writes);
            if (audit != null) audit.Current = samples.Count;
            var audited = meter.CommittedRows;
            var logical = meter.TransactionRows;
            var start = Stopwatch.GetTimestamp();
            await execute();
            if (action == "tax-report")
            {
                fiscalRows.Add(meter.TransactionRows - logical);
                Assert.Equal(initialCount - (fiscalRows.Count - 1) / 3, fiscalRows[^1]);
            }
            if ((commands || blocks) && action is "reconcile" or "delete")
            {
                // A fast result cannot compensate for missing the in-transaction audit.
                verifiedRows.Add(meter.CommittedRows - audited);
                Assert.Equal(initialCount - (verifiedRows.Count - 1) / 2, verifiedRows[^1]);
            }
            samples.Add(new(action, meter.Documents - docs, meter.Missing - missing, meter.Queries - pages,
                meter.Bytes - bytes, meter.Writes - writes, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        }

        // Test the two on-disk layouts using the same validated book and revision.
        // These extra reads and writes never contribute to the reference load.
        async Task CheckLayouts(DocumentReference owner, int n)
        {
            var initial = meter.Documents;
            var snapshot = await get.ExecuteAsync(owner.Id, ct);
            Assert.Equal(n, snapshot.Transactions.Count);
            Assert.Equal(n * 10d, snapshot.ConsolidatedSummary?.TotalInvestedBrl ?? 0);
            int legacy = meter.Documents - initial;
            var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, snapshot.Transactions, snapshot.Assets, close);
            await repo.CommitAsync(snapshot, [], null, snapshot.Assets, summary, ct);
            var docs = owner.Collection("consolidated");
            var state = await docs.Document("revision").GetSnapshotAsync(ct);
            var main = await docs.Document("summary").GetSnapshotAsync(ct);
            var history = await docs.Document("returns").GetSnapshotAsync(ct);
            Assert.True(history.Exists);
            var secondary = FirestoreDb.Create(db.ProjectId, client);
            var reader = new GetPortfolioUseCase(new FirestorePortfolioRepository(secondary, blocks: layout));
            var start = meter.Documents;
            var separate = await reader.ExecuteAsync(owner.Id, ct);
            int separateReads = meter.Documents - start;
            var separateSummary = 0;
            if (projected)
            {
                start = meter.Documents;
                var view = await new QueryPortfolioOverview(repo).SummaryAsync(owner.Id, ct);
                separateSummary = meter.Documents - start;
                Assert.Equal(3, separateSummary);
                Assert.Equal(n, view.TransactionCount);
                Assert.Equal(separate.Coverage!.Revision, view.Revision);
                Assert.Equal(n * 10d, view.TotalInvestedBrl);
            }
            var joined = main.ToDictionary();
            joined.Remove("separateReturns");
            joined["returnsV1"] = history.GetValue<object>("returnsV1");
            var batch = db.StartBatch();
            batch.Set(main.Reference, joined);
            // A no-op Set can keep the previous update time. Real publications stamp both documents.
            batch.Update(state.Reference, "updatedAt", FieldValue.ServerTimestamp);
            batch.Delete(history.Reference);
            await batch.CommitAsync(ct);
            start = meter.Documents;
            var embedded = await get.ExecuteAsync(owner.Id, ct);
            int embeddedReads = meter.Documents - start;
            Assert.Equal(n, embedded.Transactions.Count);
            Assert.Equal("current", embedded.Coverage!.Status);
            Assert.Equal(separate.Coverage!.Revision, embedded.Coverage.Revision);
            Assert.Equal(summary.Returns!.Revision, separate.ConsolidatedSummary!.Returns!.Revision);
            Assert.Equal(summary.Returns.Revision, embedded.ConsolidatedSummary!.Returns!.Revision);
            Assert.Equal(n * 10d, embedded.ConsolidatedSummary.TotalInvestedBrl);
            Assert.Equal(n * 10d, separate.ConsolidatedSummary.TotalInvestedBrl);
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
                Assert.Equal(n * 10d, view.TotalInvestedBrl);
                Assert.Equal(embedded.ConsolidatedSummary.TotalBalanceBrl, view.TotalBalanceBrl);
                pure.Add(new { n, embeddedSummary, separateSummary });
                if (paged)
                {
                    var initialDocs = meter.Documents;
                    var head = await ledger.ExecuteAsync(owner.Id, new(), null, null, ct);
                    var reads = meter.Documents - initialDocs;
                    Assert.StartsWith("p1.", head.QueryId);
                    Assert.Equal(n, head.KnownCount);
                    Assert.Equal(n * 10m, head.KnownAmountBrl);
                    Assert.Equal(Math.Min(50, n), head.Rows.Length);
                    Assert.Equal(2 + (blocks ? Math.Min(4, (n + 15) / 16) : Math.Min(51, n)), reads);
                    var nextReads = 0;
                    if (head.NextCursor != null)
                    {
                        initialDocs = meter.Documents;
                        var secondPage = await ledger.ExecuteAsync(owner.Id, new(), head.NextCursor, null, ct);
                        nextReads = meter.Documents - initialDocs;
                        Assert.Equal(head.QueryId, secondPage.QueryId);
                        Assert.Equal("t000050", secondPage.Rows.First().Id);
                        Assert.Equal(2 + (blocks ? 4 : Math.Min(51, n - 50)), nextReads);
                    }
                    ledgerSizes.Add(new { n, reads, nextReads });
                }
            }
        }

        if (runtime == null) await Seed(user, 0, initialCount);
        else if (distribution != null) await runtime.SeedAsync(user, initialCount, n => distribution.Dates[n], ct, SampleRow);
        else await runtime.SeedAsync(user, 1725, _ => "2025-01-02", ct);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, ct);
        async Task<object> ConvertAndMeasure(bool toBlocks, long revision, int logical)
        {
            var d = meter.Documents;
            var w = meter.Writes;
            var q = meter.Queries;
            var bytes = meter.Bytes;
            var written = meter.WriteBytes;
            var start = Stopwatch.GetTimestamp();
            var store = new FirestorePortfolioRepository(db);
            var move = await store.ConvertLedgerAsync(uid, revision, toBlocks, true, ct);
            Assert.True(move.Applied);
            Assert.Equal(logical, move.Rows);
            Assert.Equal(toBlocks ? distribution?.PhysicalCount(logical) ?? 108 : logical, move.DocumentsAfter);
            return new
            {
                move,
                reads = meter.Documents - d,
                writes = meter.Writes - w,
                pages = meter.Queries - q,
                bytes = meter.Bytes - bytes,
                writeBytes = meter.WriteBytes - written,
                elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds
            };
        }
        var conversion = adopt ? await ConvertAndMeasure(true, 1, initialCount) : null;
        meter.Collections.Clear();
        meter.IndexBytes = 0;
        meter.WriteBytes = 0;
        int count = initialCount;
        var pageResults = new List<string>();
        for (int i = 0; i < 49; i++)
        {
            CompreiNoTopo.Domain.Entities.PortfolioSnapshot? opened = null;
            await Measure("portfolio", async () =>
            {
                var snapshot = await get.ExecuteAsync(uid, ct, includeAlerts: true, useProjection: projected);
                opened = snapshot;
                Assert.Equal(i / 12 * 2 + 1, snapshot.Coverage!.Revision);
                Assert.Equal(snapshot.Coverage.Revision, snapshot.Coverage.ProjectionRevision);
                Assert.Equal(count, snapshot.Assets.Single().Quantity);
                Assert.Equal(count, snapshot.Transactions.Select(t => t.Id).Distinct().Count());
                Assert.Equal(count, snapshot.Transactions.Count);
                Assert.Equal(count * 10d, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
            });
            if (i % 3 == 0 && i < 42) await Measure("income-evidence", async () =>
            {
                if (!combine)
                {
                    var snapshot = await get.ExecuteAsync(uid, ct);
                    Assert.Empty(archive.Project(snapshot.Transactions, close));
                    return;
                }
                var evidence = await projection.OptionalAsync(opened!, ct);
                Assert.NotNull(evidence);
                Assert.True(evidence.ManagementOnly);
                Assert.Equal(opened!.Coverage!.Revision, evidence.Revision);
                Assert.Empty(evidence.Evidence);
                Assert.Empty(evidence.Contributions);
            });
            if (i % 4 == 0 && i <= 40) await Measure("tax-report", async () =>
            {
                var data = await repo.ReadCompleteAsync(uid, ct);
                var inputs = await repo.ReadTaxInputsAsync(uid, data.RequireComplete(uid).Coverage!.ImportEpoch, ct);
                var report = TaxReport.Build(data, uid, 2025, close, inputs);
                Assert.Equal(2025, report.Year);
                Assert.Equal(Enumerable.Range(0, count).Select(n => $"t{n:D6}"), data.Transactions.Select(t => t.Id));
                fiscal.Add(new { data.Transactions, report });
            });
            if (i is 10 or 38) await Measure("ledger", async () =>
            {
                var page = await ledger.ExecuteAsync(uid, new(), null, null, ct);
                Assert.Equal(paged, LedgerIndex.IsPaged(page.QueryId));
                Assert.Equal(count, page.KnownCount);
                Assert.Equal(count, page.TotalCount);
                Assert.Equal(count * 10m, page.KnownAmountBrl);
                Assert.Equal(count * 10m, page.Months.Sum(m => m.AmountBrl));
                var ids = Enumerable.Range(0, count);
                if (distribution != null)
                {
                    var first = DateOnly.ParseExact(distribution.Dates.Take(count).Min(StringComparer.Ordinal)!,
                        "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    Assert.Equal((close.Year - first.Year) * 12 + close.Month - first.Month + 1, page.Months.Length);
                    ids = ids.OrderByDescending(x => distribution.Dates[x], StringComparer.Ordinal).ThenBy(x => x);
                    pageResults.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(new { page.Rows, page.Months }))));
                }
                else Assert.Equal(24, page.Months.Length);
                Assert.Equal(0m, page.Months.Last().AmountBrl);
                Assert.Equal(ids.Take(50).Select(x => $"t{x:D6}"), page.Rows.Select(r => r.Id));
                Assert.NotNull(page.NextCursor);
            });
            if (i % 12 == 11)
            {
                await Measure("reconcile", async () => await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, ct));
                await Measure("delete", async () =>
                {
                    var result = await new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync(uid, $"t{--count:D6}", ct);
                    Assert.True(result.Found);
                });
            }
        }
        await Measure("maintenance", () => repo.RunMaintenanceAsync(true, false, AssertDiagnostic, ct));
        await Measure("fundamentals-positions", async () =>
        {
            var positions = await user.Collection("assets").Select("ownerId", "quantity", "ticker", "assetClass").GetSnapshotAsync(ct);
            Assert.Single(positions.Documents);
        });
        Assert.Equal(86, samples.Count);
        Assert.Equal(initialCount - 4, count);
        Assert.True(samples.Sum(s => s.Reads) > 0);
        var collections = new Dictionary<string, int>(meter.Collections);
        var indexBytes = meter.IndexBytes;
        var writeBytes = meter.WriteBytes;
        var pageQueries = meter.DateQueries.ToArray();
        if (distribution != null && paged) Assert.InRange(pageQueries.Length, 2, 106);
        else Assert.Equal(paged ? 2 : 0, pageQueries.Length);
        if (paged) Assert.InRange(indexBytes, 1, 8 * 65536);
        if (combine)
        {
            var evidence = samples.Where(s => s.Action == "income-evidence").ToList();
            Assert.Equal(14, evidence.Count);
            Assert.All(evidence, sample => Assert.Equal((0, 0, 0, 0), (sample.Reads, sample.Misses, sample.Pages, sample.Writes)));
        }
        if (audit != null)
        {
            audit.Actions.AddRange(samples);
            return;
        }
        var largestBlock = meter.LargestBlock;
        // The auxiliary boundary fixtures start as blocks without a revision.
        // They do not participate in either the migration or the 86 actions.
        if (adopt)
        {
            repo = new FirestorePortfolioRepository(db, blocks: layout, reuseCommandReads: true);
            get = new GetPortfolioUseCase(repo, overview: repo);
            ledger = new QueryLedgerHandler(new LedgerReader(repo, repo), new NoMarket(), new FixtureClock());
        }
        var density = new List<object>();
        if (layout != null && distribution == null)
        {
            Assert.InRange(largestBlock, 1, 64 * 1024);
            foreach (int perDay in new[] { 1, 2, 4, 16 })
            {
                var owner = db.Collection("users").Document($"density-{perDay}");
                await layout.SeedAsync(owner, 1725, i => close.AddDays(-i / perDay).ToString("yyyy-MM-dd"), ct);
                var start = meter.Documents;
                var bytes = meter.Bytes;
                var queries = meter.Queries;
                var snapshot = await repo.ReadCompleteAsync(owner.Id, ct);
                Assert.Equal(1725, snapshot.Transactions.Count);
                Assert.Equal(17250, snapshot.Transactions.Sum(t => t.TotalBrl));
                var reads = meter.Documents - start;
                Assert.Equal((1725 + perDay - 1) / perDay, reads);
                density.Add(new { perDay, reads, pages = meter.Queries - queries, bytes = meter.Bytes - bytes });
            }
        }
        foreach (int size in distribution == null ? new[] { 0, 1, 249, 250, 251, 1725, 20000 } : Array.Empty<int>())
        {
            var owner = db.Collection("users").Document($"case-{size}");
            if (layout == null) await Seed(owner, 0, size);
            else await layout.SeedAsync(owner, size, _ => "2025-01-02", ct);
            await CheckLayouts(owner, size);
        }
        var replicas = new List<int>();
        if (projected)
        {
            // Cold and warm reads on two replicas are isolated from the denominator.
            var first = new FirestorePortfolioRepository(db, blocks: runtime);
            var second = new FirestorePortfolioRepository(FirestoreDb.Create(db.ProjectId, client), blocks: runtime);
            foreach (var adapter in new[] { first, second, first, second })
            {
                var start = meter.Documents;
                var snapshot = await adapter.ReadOpeningAsync(uid, ct);
                replicas.Add(meter.Documents - start);
                Assert.Equal(count, snapshot.RequireComplete(uid).RequireCurrent().Transactions.Count);
                Assert.Equal(count * 10d, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
            }
            var physical = !blocks ? count :
                distribution?.PhysicalCount(count) ?? (count + DailyBlocks.Capacity - 1) / DailyBlocks.Capacity;
            Assert.Equal(new[] { physical + 4, physical + 4, 4, 4 }, replicas);
        }
        object? rollback = null;
        if (adopt)
        {
            var store = new FirestorePortfolioRepository(db);
            var latest = (await store.ReadCompleteAsync(uid, ct)).RequireCurrent();
            rollback = await ConvertAndMeasure(false, latest.Coverage!.Revision, count);
            var restored = (await store.ReadCompleteAsync(uid, ct)).RequireCurrent();
            Assert.Equal(latest.Transactions, restored.Transactions);
            Assert.Equal(latest.Coverage.Revision, restored.Coverage!.Revision);
        }
        var grouped = samples.GroupBy(s => s.Action).Select(g =>
        {
            var sorted = g.Select(x => x.Ms).Order().ToArray();
            double P(double p) => Math.Round(sorted[(int)Math.Ceiling(p * sorted.Length) - 1], 2);
            return new
            {
                action = g.Key,
                calls = g.Count(),
                reads = g.Sum(x => x.Reads),
                misses = g.Sum(x => x.Misses),
                pages = g.Sum(x => x.Pages),
                bytes = g.Sum(x => x.Bytes),
                writes = g.Sum(x => x.Writes),
                p50 = P(.50),
                p95 = P(.95)
            };
        });
        var ledgerMetrics = new
        {
            path = paged ? "page" : "full.unavailable",
            indexBytes,
            pageQueries,
            ledgerSizes,
            boundaryQueries = meter.DateQueries.Skip(pageQueries.Length).ToArray()
        };
        var fiscalResults = fiscal.Select(value => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(value)))).ToArray();
        var variant = (blocks, commands, paged, projected, combine) switch
        {
            (true, true, _, _, _) => optimized ? "blocks-optimized" : "blocks-commands",
            (true, _, _, _, _) => "blocks",
            (_, true, _, _, _) => "commands",
            (_, _, true, _, _) => "ledger",
            (_, _, _, true, _) => "opening",
            (_, _, _, _, true) => "inclusion",
            _ => null
        };
        var profile = distribution == null ? null : new
        {
            initialCount,
            distribution.RowBytes,
            pageResults,
            physicalCounts = Enumerable.Range(0, 5).Select(i => distribution.PhysicalCount(initialCount - i)).ToArray()
        };
        var report = new
        {
            conversion,
            rollback,
            ledgerMetrics,
            verifiedRows,
            fiscalRows,
            fiscalResults,
            density,
            largestBlock,
            writeBytes,
            profile,
            scenario = variant == null ? "portfolio-v1" : "portfolio-e06-" + variant,
            close,
            sizes,
            pure,
            replicas,
            documents = samples.Sum(s => s.Reads),
            collections,
            grouped,
            samples
        };
        var path = Environment.GetEnvironmentVariable("E01_REPORT")!;
        if (distribution != null)
            path = Path.Combine(Path.GetDirectoryName(path)!, $"distribution-{variant ?? "reference"}.json");
        else if (variant != null) path = Path.Combine(Path.GetDirectoryName(path)!, $"workload-{variant}.json");
        await File.WriteAllTextAsync(path,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), ct);

        static void AssertDiagnostic(string message) => Assert.DoesNotContain("isolated", message);
    }
}
