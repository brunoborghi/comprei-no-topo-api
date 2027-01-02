using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using CompreiNoTopo.Tests.Infrastructure;
using CompreiNoTopo.Tests.Settings;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Analytics;

/// One event for each execution of a routine, by its entry point and against the emulator.
[Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
public sealed class RoutineEventsTests : IDisposable
{
    private const string Emulator = "127.0.0.1:18631";

    private readonly RecordedEvents _events = new();
    private readonly IConfigurationRoot _config = new ConfigurationBuilder().AddInMemoryCollection().Build();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Nothing _net = new();
    private readonly FirestoreDb _db;
    private readonly FirestoreDbFactory _factory;
    private readonly JobReservations _jobs;
    private readonly Keeper _keeper = new();

    public RoutineEventsTests()
    {
        _db = new FirestoreDbBuilder
        {
            ProjectId = "demo-measured-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        _factory = new(_db);
        _jobs = new(_factory, _config);
    }

    public void Dispose() => _cache.Dispose();

    /// Every source is out.
    private sealed class Nothing : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    private sealed class Keeper : IPortfolioMaintenance
    {
        public Exception? Failure;
        public bool IsConfigured => true;
        public Task RunReservedMaintenanceAsync(JobLease lease, bool recover, bool purge, Action<string> report, CancellationToken ct) =>
            Failure is null ? Task.CompletedTask : throw Failure;
        public Task PublishHistoryAsync(PortfolioSnapshot basis, IReadOnlyList<MonthlyWealthPoint> points, JobPublication publication, CancellationToken ct) => Task.CompletedTask;
    }

    /// Two months of returns and no history: what the recovery looks for. Without market data it cannot finish.
    private sealed class Books(bool pending) : IPortfolioReader
    {
        public bool IsConfigured => true;
        public Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct) => ReadCompleteAsync(uid, ct);
        public Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct)
        {
            var report = new ReturnReport("v1", "R1", "2026-02-28", "modified_dietz_monthly", new("portfolio", "all", [], []), [], [])
            {
                DailyTwr = new("fixture", [new("2026-01", 1, null, null, false, [], []), new("2026-02", 1, null, null, false, [], [])])
            };
            var summary = new PortfolioConsolidatedSummary(0, 0, 0, 0, null, [], "2026-02-28", DividendsSummary: new(0, 0, 0, 0, 0, [], [], []), Returns: pending ? report : null);
            return Task.FromResult(new PortfolioSnapshot(uid, [], [], [], [], [], [], "2026-02-28", summary, new(1, 1, 0, 0, 0, true, "current")));
        }
    }

    private MarketRoutines Routines(IPortfolioReader? books = null, IProductEvents? events = null)
    {
        events ??= _events;
        var shared = new FirestoreSharedMarketRepository(_factory);
        var b3 = new B3OfficialMarketDataService(_net, _cache);
        var proxy = new MarketProxyService(_net, _cache, shared);
        var ddm = new DadosDeMercadoService(_net, _cache);
        var treasury = new TreasuryPriceService(_net, _cache, ddm, shared);
        var tables = new FundamentalsWorker(_factory, _net, _config, LiveSettings.Defaults, NullLogger<FundamentalsWorker>.Instance);
        var market = new MarketEnrichment(tables, _factory, _net, _cache, _config, LiveSettings.Defaults, NullLogger<MarketEnrichment>.Instance);
        var official = new OfficialMarketCollector(_factory, new BrazilDisclosures(_net, _cache), new EdgarDisclosures(_net, _config, _cache), b3, treasury,
            proxy, _net, _cache, _config, LiveSettings.Defaults, NullLogger<OfficialMarketCollector>.Instance, PortfolioReleases.Empty);
        books ??= new Books(false);
        var history = new WealthHistoryBackfill(_keeper, _jobs, treasury, new OfflineQuoteProvider(), NullLogger<WealthHistoryBackfill>.Instance,
            PortfolioReleases.Empty, LiveSettings.Defaults);
        return new(_jobs, _config, books, treasury, b3, new CvmFiiDividendsService(_net), proxy, new OfficialDividendCacheSyncService(shared, b3, proxy),
            shared, _factory, ddm, new PortfolioMaintenanceWorker(_keeper, _config, _jobs, NullLogger<PortfolioMaintenanceWorker>.Instance, events), tables,
            new PortfolioFundamentalsWorker(books, market, _config, LiveSettings.Defaults, NullLogger<PortfolioFundamentalsWorker>.Instance, official, _jobs, history,
                events: events), NullLogger<MarketRoutines>.Instance, PortfolioReleases.Empty, events: events);
    }

    private static Task<bool> Part(JobReservations jobs, string key, Func<bool> work) =>
        jobs.RunAsync(key, "v1", TimeSpan.FromSeconds(30), (_, _) => Task.FromResult(work()), ok => ok, default);

    private Task Hold(string key) => _db.Collection("jobSlots").Document(JobLease.Digest("live/" + key))
        .SetAsync(new { generation = 0L, token = "another", until = DateTime.UtcNow.AddMinutes(5), run = "another" });

    private async Task<string[]> Round(params Func<Task>[] parts)
    {
        var round = new JobRound(ServerJob.WealthBackfill, _jobs, _events);
        try
        {
            foreach (var part in parts)
                await round.RunAsync(async () => { await part(); return true; });
        }
        catch (Exception) { /* The event is what matters here. */ }
        await round.TellAsync();
        return _events.Take();
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task ManyReservationsAreOneEvent()
    {
        Assert.Equal(["server_job_completed wealth_backfill ok"], await Round(() => Part(_jobs, "history/A", () => true), () => Part(_jobs, "history/B", () => true)));
        // All of them done before.
        Assert.Empty(await Round(() => Part(_jobs, "history/A", () => true), () => Part(_jobs, "history/B", () => true)));
        // One done before and one that runs.
        Assert.Equal(["server_job_completed wealth_backfill ok"], await Round(() => Part(_jobs, "history/A", () => true), () => Part(_jobs, "history/C", () => true)));
        Assert.Equal(["server_job_completed wealth_backfill partial"], await Round(() => Part(_jobs, "history/D", () => true), () => Part(_jobs, "history/E", () => false)));

        await Hold("history/F");
        Assert.Empty(await Round(() => Part(_jobs, "history/F", () => true)));
        Assert.Equal(["server_job_completed wealth_backfill partial"], await Round(() => Part(_jobs, "history/G", () => true), () => Part(_jobs, "history/F", () => true)));

        Assert.Equal(["server_job_failed wealth_backfill InvalidDataException"],
            await Round(() => Part(_jobs, "history/H", () => true), () => Part(_jobs, "history/I", () => throw new InvalidDataException("synthetic"))));
        // The routine goes on after a part that fails.
        Assert.Equal(["server_job_completed wealth_backfill partial"],
            await Round(() => Record.ExceptionAsync(() => Part(_jobs, "history/J", () => throw new InvalidDataException("synthetic")))));
        // The reservation is lost in the middle of the only part.
        Assert.Equal(["server_job_failed wealth_backfill JobUnavailableException"],
            await Round(() => Part(_jobs, "history/K", () => throw new JobUnavailableException())));

        _config["Jobs:Role"] = "rehearsal";
        Assert.Empty(await Round(() => Part(_jobs, "history/L", () => true)));
        Assert.Empty(await Round(() => Part(_jobs, "history/M", () => throw new InvalidDataException("synthetic"))));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task TheRecoveryOfTheHistoryIsOneEventForEveryPortfolio()
    {
        _config["Market:OfficialOwners"] = "owner-a,owner-b";
        await Routines(new Books(true)).Fundamentals(default);
        // The two tables of the market and the history of the two portfolios. Every source is out, and there is no position to refresh.
        Assert.Equal(4, (await _db.Collection("jobRuns").WhereEqualTo("status", "failed").GetSnapshotAsync()).Count);
        Assert.DoesNotContain("owner-", _events.Everything);
        Assert.All(_events.Sent, e => Assert.Null(e.Account));
        Assert.Equal(["server_job_completed sync_fundamentals partial", "server_job_completed wealth_backfill partial"], _events.Take());

        // Nobody has anything to recover.
        await Routines().Fundamentals(default);
        Assert.Equal(["server_job_completed sync_fundamentals partial"], _events.Take());
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task TheMaintenanceHasItsOwnEvent()
    {
        _config["Portfolio:Maintenance"] = "diagnose";
        _keeper.Failure = new InvalidDataException("synthetic");
        await Assert.ThrowsAsync<InvalidDataException>(() => Routines().Fundamentals(default));
        Assert.Equal(["server_job_failed portfolio_maintenance InvalidDataException"], _events.Take());

        _keeper.Failure = null;
        await Routines().Fundamentals(default);
        Assert.Contains("server_job_completed portfolio_maintenance ok", _events.Take());
        await Routines().Fundamentals(default);
        Assert.DoesNotContain(_events.Take(), e => e.Contains("portfolio_maintenance"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task TheOfficialCollectionAndTheFlowTellHowTheyEnded()
    {
        SyncOfficialMarketDataRequest request = new(["TEST3"], [2024], SyncCotahist: true, SyncDividends: false, SyncPtax: false, SyncCvmFii: false, SyncUsCloses: false);
        var outcome = await Routines().Official(request, default);
        Assert.Equal(["server_job_completed sync_official partial"], _events.Take());

        // The service of the events out, and the same answer.
        foreach (var run in (await _db.Collection("jobRuns").GetSnapshotAsync()).Documents) await run.Reference.DeleteAsync();
        var broken = new RecordedEvents { Broken = true };
        var again = await Routines(events: broken).Official(request, default);
        Assert.Single(broken.Sent);
        Assert.Equal((outcome.Status, outcome.Completed), (again.Status, again.Completed));
        Assert.Equal(outcome.Body.GetProperty("pending").GetRawText(), again.Body.GetProperty("pending").GetRawText());

        // Refused before anything runs.
        Assert.Equal(400, (await Routines().Official(request with { Years = [1990] }, default)).Status);
        Assert.Empty(_events.Sent);
        // The portfolios cannot be read: the routine answers 503, and it failed.
        Assert.Equal(503, (await Routines().Official(new(), default)).Status);
        Assert.StartsWith("server_job_failed sync_official ", Assert.Single(_events.Take()));

        var flow = await Record.ExceptionAsync(() => Routines().Flow(default));
        var told = Assert.Single(_events.Take());
        Assert.Equal(flow is null ? "server_job_completed sync_investor_flow partial" : "server_job_failed sync_investor_flow " + flow.GetType().Name, told);

        _config["Market:PauseOfficialPublication"] = "true";
        await Routines().Flow(default);
        await Routines().Official(request, default);
        Assert.Empty(_events.Sent);
    }
}
