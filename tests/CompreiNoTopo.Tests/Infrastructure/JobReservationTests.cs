using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class JobReservationTests
{
    [Fact]
    public void HttpReplicasDoNotStartPortfolioOrMarketJobs()
    {
        foreach (var job in new[] { typeof(PortfolioFundamentalsWorker), typeof(PortfolioMaintenanceWorker),
            typeof(FundamentalsWorker), typeof(WealthHistoryBackfill) })
            Assert.False(typeof(IHostedService).IsAssignableFrom(job), job.Name);
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("rehearsal")]
    public void IsolatedHostExposesOnlyTheAuthenticatedTriggersAndHealth(string role)
    {
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Jobs:Role", role);
            builder.UseEnvironment("Production");
        });
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.Equal(["/api/health", "/api/v1/admin/alerts/evaluate", "/api/v1/admin/market/sync-fundamentals", "/api/v1/admin/market/sync-investor-flow",
            "/api/v1/admin/market/sync-official"], routes.Select(route => route.RoutePattern.RawText).Order(StringComparer.Ordinal));
        Assert.All(routes.Where(r => r.RoutePattern.RawText != "/api/health"), route =>
            Assert.Equal("MarketJob", route.Metadata.GetMetadata<IAuthorizeData>()?.Policy));
    }

    private sealed class Probe : HttpMessageHandler
    {
        internal int InFlight;
        internal int Requests;
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Interlocked.Increment(ref InFlight);
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref InFlight); }
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task ProviderLimitCountsRetriesAndReleasesAfterCancellation()
    {
        var probe = new Probe();
        using var client = new HttpClient(new JobProviderHandler(new JobProviderLimits()) { InnerHandler = probe });
        using var invocation = JobProviderHandler.Begin();
        using var cancel = new CancellationTokenSource();
        var first = client.GetAsync("https://a.b3.com.br/d", cancel.Token);
        var second = client.GetAsync("https://b.b3.com.br/d");
        var waiting = client.GetAsync("https://a.b3.com.br/d");
        Assert.Equal(2, probe.InFlight);
        var other = client.GetAsync("https://sec.gov/d");
        Assert.Equal(3, probe.InFlight);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        probe.Release.SetResult();
        await Task.WhenAll(second, waiting, other);
        await client.GetAsync("https://a.b3.com.br/d");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://a.b3.com.br/d"));
        Assert.Equal(5, probe.Requests);
    }

    private static FirestoreDb Database()
    {
        Assert.Equal("127.0.0.1:18631", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        return new FirestoreDbBuilder
        {
            ProjectId = "demo-jobs-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
    }

    private static JobReservations Replica(FirestoreDb db, string role = "compatibility") =>
        new(new FirestoreDbFactory(db), new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Jobs:Role"] = role }).Build());

    private static Task<int> Publish(FirestoreDb db, JobLease lease, double price) =>
        OfficialSeries.Publish(db, "PETR4", "b3.raw", new Dictionary<string, double> { ["2025-05"] = price },
            DateTimeOffset.UtcNow, default, lease.Step("cotahist-2025-PETR4"));

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task TwoWorkersExpiryAndLostResponsePublishOneRevision()
    {
        var db = Database();
        var a = Replica(db);
        var b = Replica(db);
        var ttl = TimeSpan.FromSeconds(45);
        var first = await a.ReserveAsync("official", "v1", ttl, default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => b.ReserveAsync("official", "v1", ttl, default));
        await Assert.ThrowsAsync<JobUnavailableException>(() => b.ReserveAsync("official", "v2", ttl, default));
        await db.Collection("jobSlots").Document(first.Slot).UpdateAsync("until", DateTime.UnixEpoch);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, first, 10));
        var next = await b.ReserveAsync("official", "v1", ttl, default);
        Assert.Equal(2, next.Attempt);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, first, 11));
        Assert.Equal(1, await Publish(db, next, 12));
        await db.Collection("jobSlots").Document(first.Slot).UpdateAsync("until", DateTime.UnixEpoch);
        var resumed = await a.ReserveAsync("official", "v1", ttl, default);
        Assert.True(resumed.Step("cotahist-2025-PETR4").Completed);
        Assert.Equal(0, await Publish(db, resumed, 99));
        await a.FinishAsync(resumed, true, "42", default);
        Assert.Equal(42, await b.RunAsync<int>("official", "v1", ttl,
            (_, _) => throw new InvalidOperationException("Replay must return the receipt."), _ => true, default));
        Assert.Single((await db.Collection("market/shared/monthlyCloses/PETR4/seriesRevisions").GetSnapshotAsync()).Documents);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task RehearsalDrainAndReversalRejectBothFormerPublishers()
    {
        var db = Database();
        var old = Replica(db);
        var worker = Replica(db, "worker");
        var simulation = Replica(db, "rehearsal");
        var ttl = TimeSpan.FromSeconds(40);
        var preview = await simulation.ReserveAsync("official", "v1", ttl, default);
        Assert.Equal(1, await Publish(db, preview, 8));
        Assert.False((await db.Document("market/shared/monthlyCloses/PETR4").GetSnapshotAsync()).Exists);
        var legacy = await old.ReserveAsync("official", "v1", ttl, default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => worker.ReserveAsync("official", "v1", ttl, default));
        await old.SwitchAsync("compatibility", "drained", default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, legacy, 9));
        await old.SwitchAsync("drained", "worker", default);
        var active = await worker.ReserveAsync("official", "v1", ttl, default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, legacy, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.SwitchAsync("worker", "compatibility", default));
        await worker.SwitchAsync("worker", "drained", default);
        await worker.SwitchAsync("drained", "compatibility", default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, active, 11));
        await Assert.ThrowsAsync<JobUnavailableException>(() => Publish(db, legacy, 12));
        var resumed = await old.ReserveAsync("official", "v1", ttl, default);
        Assert.Equal(1, await Publish(db, resumed, 13));
        await old.FinishAsync(resumed, true, "42", default);
        var receipt = db.Collection("jobRuns").Document(resumed.Run);
        var before = await receipt.GetSnapshotAsync();
        await old.SwitchAsync("compatibility", "drained", default);
        await old.SwitchAsync("drained", "worker", default);
        Assert.Equal(42, await worker.RunAsync<int>("official", "v1", ttl,
            (_, _) => throw new InvalidOperationException("A completed version must survive cutover."), _ => true, default));
        Assert.Equal(before.UpdateTime, (await receipt.GetSnapshotAsync()).UpdateTime);
        var next = await worker.ReserveAsync("official", "v2", ttl, default);
        Assert.Equal("worker", next.Role);
        Assert.Equal(resumed.Generation + 2, next.Generation);
        Assert.NotEqual(resumed.Run, next.Run);
        Assert.Single((await db.Collection("market/shared/monthlyCloses/PETR4/seriesRevisions").GetSnapshotAsync()).Documents);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task CompetingReservationsAdmitOneExecutorAndFenceEveryPublication()
    {
        var db = Database();
        var one = Replica(db);
        var two = Replica(db);
        async Task<JobLease?> Try(JobReservations replica)
        {
            try { return await replica.ReserveAsync("fundamentals", "snapshot", TimeSpan.FromSeconds(30), default); }
            catch (JobUnavailableException) { return null; }
        }
        var contenders = await Task.WhenAll(Try(one), Try(two));
        var lease = Assert.Single(contenders.OfType<JobLease>());
        var doc = db.Document("marketFundamentals/resultado");
        var prior = await doc.GetSnapshotAsync();
        await one.SwitchAsync("compatibility", "drained", default);
        await Assert.ThrowsAsync<JobUnavailableException>(() => JobDocuments.SaveAsync(prior,
            new() { ["count"] = 999 }, lease.Step("table"), default));
        var factory = new FirestoreDbFactory(db);
        var events = new FirestoreSharedMarketRepository(factory);
        await Assert.ThrowsAsync<JobUnavailableException>(() =>
            events.PublishOfficialEventsAsync("PETR4", [], null, null, default, lease.Step("events")));
        var flow = new FirestoreInvestorFlowStore(factory);
        await Assert.ThrowsAsync<JobUnavailableException>(() =>
            flow.SaveAsync("b3_bdi", [new("2025-01-02", 1, 2, 3, 4)], DateTimeOffset.UtcNow, default, lease.Step("flow")));
        Assert.False((await doc.GetSnapshotAsync()).Exists);
        Assert.False((await db.Document("market/shared/corporateEvents/PETR4").GetSnapshotAsync()).Exists);
        Assert.Empty((await flow.ReadAsync(default)).Sessions);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task UnavailableFlowPersistsOnlyRetentionAndAllowsRetryInAnotherReplica()
    {
        var db = Database();
        var factory = new FirestoreDbFactory(db);
        var store = new FirestoreInvestorFlowStore(factory);
        var ttl = TimeSpan.FromSeconds(45);
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var day = start.ToString("yyyy-MM-dd");
        var original = await store.SaveAsync("b3_bdi", [new(day, 1, 2, 3, 4)], start, default);
        var simulation = await Replica(db, "rehearsal").ReserveAsync("flow", "v1", ttl, default);
        Assert.True((await store.SaveAsync("b3_bdi", [], start.AddMinutes(1), default, simulation.Step("history"))).Retained);
        Assert.False((await store.ReadAsync(default)).Retained);
        var active = Replica(db);
        var lost = await active.ReserveAsync("flow", "v1", ttl, default);
        await db.Collection("jobSlots").Document(lost.Slot).UpdateAsync("until", DateTime.UnixEpoch);
        await Assert.ThrowsAsync<JobUnavailableException>(() =>
            store.SaveAsync("b3_bdi", [], start.AddMinutes(2), default, lost.Step("history")));
        Assert.False((await store.ReadAsync(default)).Retained);
        var failed = await active.ReserveAsync("flow", "v1", ttl, default);
        await store.SaveAsync("b3_bdi", [], start.AddMinutes(3), default, failed.Step("history"));
        await active.FinishAsync(failed, false, "", default);
        var cold = new FirestoreInvestorFlowStore(factory);
        var retained = await cold.ReadAsync(default);
        Assert.True(retained.Retained);
        Assert.Equal(original.UpdatedAt, retained.UpdatedAt);
        Assert.Equal(original.Sessions, retained.Sessions);
        var retry = await Replica(db).ReserveAsync("flow", "v1", ttl, default);
        Assert.False(retry.Step("history").Completed);
        await cold.SaveAsync("b3_bdi", [new(day, 8, 2, 3, 4)], start.AddMinutes(4), default, retry.Step("history"));
        await active.FinishAsync(retry, true, "true", default);
        var latest = await store.ReadAsync(default);
        Assert.False(latest.Retained);
        Assert.Equal(8, Assert.Single(latest.Sessions).ForeignMn);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task MaintenanceRestartsAtTheCommittedPageInAnotherProcess()
    {
        var db = Database();
        for (var i = 0; i < 5; i++)
            await db.Document($"users/u/portfolioBackups/id-{i}").SetAsync(new { invalid = true });
        async Task<int> Scan(string version)
        {
            var messages = new List<string>();
            var adapter = new FirestorePortfolioRepository(db);
            return await Replica(db).RunAsync("maintenance", version, TimeSpan.FromSeconds(40), async (lease, ct) =>
            {
                await adapter.RunReservedMaintenanceAsync(lease, true, true, messages.Add, ct);
                return messages.Count(m => m.StartsWith("isolated", StringComparison.Ordinal));
            }, _ => true, default);
        }
        Assert.Equal(4, await Scan("one"));
        Assert.Equal(1, await Scan("two"));
        Assert.Equal(4, await Scan("three"));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task HistoryBackfillKeepsTheWholeProjectionCurrentAndRejectsUnversionedChanges()
    {
        var db = Database();
        var portfolio = new FirestorePortfolioRepository(db);
        await db.Document("users/u/transactions/t").SetAsync(new
        {
            ownerId = "u",
            date = "2025-01-02",
            type = "Compra",
            ticker = "TEST3",
            assetClass = "Ações BR",
            quantity = 1,
            unitPrice = 10,
            totalBrl = 10
        });
        await new ReconcilePortfolioUseCase(portfolio, portfolio, portfolio).ExecuteAsync("u", default);
        var before = await portfolio.ReadCompleteAsync("u", default);
        var lease = await Replica(db).ReserveAsync("history", "v1", TimeSpan.FromSeconds(45), default);
        MonthlyWealthPoint[] points = [new("2025-01", "Jan", 10, 10), new("2025-02", "Fev", 10, 10)];
        await portfolio.PublishHistoryAsync(before, points, lease.Step("u"), default);
        var current = (await portfolio.ReadCompleteAsync("u", default)).RequireCurrent();
        Assert.Equal(before.Coverage!.Revision, current.Coverage!.Revision);
        Assert.Equal(points, current.ConsolidatedSummary!.MonthlyHistory);
        await db.Document("users/u").SetAsync(new { ownerId = "u" });
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            portfolio.PublishHistoryAsync(current, points, lease.Step("changed"), default));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task UnsuccessfulAttemptsAreBoundedAndDoNotPoisonANewVersion()
    {
        var replica = Replica(Database());
        var ttl = TimeSpan.FromSeconds(60);
        for (var i = 0; i < 3; i++)
            Assert.False(await replica.RunAsync("table", "v1", ttl, (_, _) => Task.FromResult(false), ok => ok, default));
        await Assert.ThrowsAsync<JobUnavailableException>(() => replica.ReserveAsync("table", "v1", ttl, default));
        Assert.True(await replica.RunAsync("table", "v2", ttl, (_, _) => Task.FromResult(true), ok => ok, default));
    }
}
