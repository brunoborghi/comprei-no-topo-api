using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class AdminDividendReconciliationTests
{
    [Fact]
    public async Task AdminCacheDocument_StaleUpdatedAt_StillReturnsEventsAndUpdatedAt()
    {
        var repo = new InMemorySharedMarketRepository();
        var stale = DateTimeOffset.UtcNow.AddDays(-10).ToString("O");
        var events = new List<ServerCorporateEvent>
        {
            new("petr-old", "PETR4", "dividend", "2018-05-22", "2018-06-10", 0.05, null, null, null, "BRL", "b3", "Dividendo")
        };
        repo.Seed(new CorporateEventsCacheDocument("PETR4", events, stale, null, null, null));

        var interactive = await repo.GetCachedCorporateEventsAsync("PETR4", TimeSpan.FromHours(24), CancellationToken.None);
        var document = await repo.GetCorporateEventsCacheDocumentAsync("PETR4", CancellationToken.None);

        Assert.Null(interactive);
        Assert.NotNull(document);
        Assert.Equal(stale, document!.UpdatedAt);
        Assert.Single(document.Events);
        Assert.Equal("2018-05-22", document.Events[0].ExDate);
    }

    [Fact]
    public async Task B3ProbeTimeout_ReturnsFailureWithoutWritingCache()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var b3 = new B3OfficialMarketDataService(
            new StubHttpClientFactory(new DelayHandler(TimeSpan.FromSeconds(2))),
            cache);
        var probe = await b3.ProbeOfficialDividendsAsync("PETR4", CancellationToken.None, TimeSpan.FromMilliseconds(80));

        Assert.Equal("timeout", probe.Status);
        Assert.True(probe.ElapsedMs >= 0);
        Assert.Equal(0, probe.EventCount);
    }

    [Fact]
    public async Task Diagnose_DoesNotWriteSharedCache()
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4",
            [new("petr-cache", "PETR4", "jcp", "2026-04-23", null, 0.66, null, null, null, "BRL", "yahoo", "Provento")],
            DateTimeOffset.UtcNow.AddDays(-3).ToString("O"),
            null, null, null));
        var probes = new FakeDividendMarketProbe
        {
            B3 = new DividendSourceProbeResult("b3", "timeout", 12040, 0, 0, null, null, "Timeout ao ler a B3.", [], true),
            Yahoo = FakeDividendMarketProbe.Ok("yahoo",
            [
                new("petr-yahoo", "PETR4", "jcp", "2026-04-23", null, 0.66, null, null, null, "BRL", "yahoo", "Provento")
            ])
        };
        var service = CreateService(repo, probes);

        var diagnosis = await service.DiagnoseAsync("PETR4", CancellationToken.None);

        Assert.Equal("timeout", diagnosis.Sources.Single(s => s.Source == "b3").Status);
        Assert.Equal(0, diagnosis.Sources.Single(s => s.Source == "yahoo").PaymentDateCoveragePct);
        Assert.NotNull(diagnosis.Cache);
        Assert.Equal(0, repo.SaveCount);
        Assert.Equal(0, repo.ReplaceCount);
    }

    [Fact]
    public async Task Preview_Trxf11CvmThroughSeptember_ListsUnreplacedExitsAndLeavesCache()
    {
        var repo = new InMemorySharedMarketRepository();
        var cacheEvents = new List<ServerCorporateEvent>
        {
            new("trxf-sep", "TRXF11", "dividend", "2026-09-30", "2026-10-15", 0.93, null, null, null, "BRL", "cvm", "Rendimento"),
            new("extra", "TRXF11", "dividend", "2026-09-29", "2026-10-14", 0.1, null, null, null, "BRL", "b3", "Rendimento"),
            new("trxf-oct", "TRXF11", "dividend", "2026-10-31", "2026-11-14", 0.94, null, null, null, "BRL", "b3", "Rendimento"),
            new("trxf-nov", "TRXF11", "dividend", "2026-11-28", "2026-12-15", 1.02, null, null, null, "BRL", "b3", "Rendimento"),
            new("trxf-dec", "TRXF11", "dividend", "2026-12-15", "2026-12-22", 1.01, null, null, null, "BRL", "b3", "Rendimento"),
            new("trxf-split", "TRXF11", "split", "2024-03-01", null, null, 11, 10, "1.1", "BRL", "b3", "Desdobramento")
        };
        repo.Seed(new CorporateEventsCacheDocument("TRXF11", cacheEvents, DateTimeOffset.UtcNow.ToString("O"), null, null, null));
        var probes = new FakeDividendMarketProbe
        {
            Cvm = FakeDividendMarketProbe.Ok("cvm",
            [
                new("trxf-cvm-sep", "TRXF11", "dividend", "2026-09-30", "2026-10-15", 0.93, null, null, null, "BRL", "cvm", "Rendimento")
            ])
        };
        probes.Cvm = probes.Cvm with { Applicable = true, Note = "Datas CVM são aproximadas (fim do mês / dia 15)." };
        var service = CreateService(repo, probes);

        var preview = await service.PreviewAsync("TRXF11", "cvm", "admin@test.com", CancellationToken.None);

        Assert.Null(preview.Version);
        Assert.Single(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-09", StringComparison.Ordinal));
        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-10", StringComparison.Ordinal));
        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-11", StringComparison.Ordinal));
        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-12", StringComparison.Ordinal));
        Assert.Contains(preview.ProposedEvents, e => e.Kind == "split");
        Assert.Equal(0, repo.ReplaceCount);
        Assert.Equal(cacheEvents.Count, repo.Peek("TRXF11")!.Events.Count);
    }

    [Fact]
    public async Task Confirm_Petr4_KeepsPastAndRecordsAdmin()
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4",
            [
                new("petr-old", "PETR4", "dividend", "2018-05-22", "2018-06-10", 0.05, null, null, null, "BRL", "yahoo", "Provento"),
                new("petr-yahoo", "PETR4", "jcp", "2026-04-23", null, 0.6631, null, null, null, "BRL", "yahoo", "Provento")
            ],
            DateTimeOffset.UtcNow.ToString("O"),
            null, null, null));
        var probes = new FakeDividendMarketProbe
        {
            B3 = FakeDividendMarketProbe.Ok("b3",
            [
                new("petr-may", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.3131, null, null, null, "BRL", "b3", "JCP"),
                new("petr-jun", "PETR4", "jcp", "2026-04-22", "2026-06-22", 0.3131, null, null, null, "BRL", "b3", "JCP")
            ])
        };
        var service = CreateService(repo, probes);

        var empty = await Assert.ThrowsAsync<DividendReconciliationException>(
            () => service.PreviewAsync("PETR4", "yahoo", "admin@test.com", CancellationToken.None));
        Assert.Contains("vazia", empty.Message, StringComparison.OrdinalIgnoreCase);

        var version = (await service.PreviewAsync("PETR4", "b3", "admin@test.com", default)).Version!;
        var result = await service.ConfirmAsync("PETR4", "b3", "admin@test.com", version, "key", default);

        Assert.Contains(result.Cache.Events, e => e.ExDate == "2018-05-22");
        Assert.Equal("b3", result.Cache.ChosenSource);
        Assert.Equal(64, result.Cache.ChosenBy!.Length);
        Assert.False(string.IsNullOrWhiteSpace(result.Cache.ChosenAt));
        Assert.Equal(1, repo.ReplaceCount);
    }

    [Fact]
    public async Task Confirm_InvalidatesMemoryCache_SoNextReadUsesFreshSeries()
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4",
            [new("petr-old-cache", "PETR4", "jcp", "2026-04-23", null, 0.66, null, null, null, "BRL", "yahoo", "Provento")],
            DateTimeOffset.UtcNow.ToString("O"),
            null, null, null));
        var memory = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), memory, repo);
        var first = await market.GetCorporateEventsAsync("PETR4", "10y", CancellationToken.None);
        Assert.Contains(first, e => e.Source == "yahoo");

        var probes = new FakeDividendMarketProbe
        {
            B3 = FakeDividendMarketProbe.Ok("b3",
            [
                new("petr-may", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.3131, null, null, null, "BRL", "b3", "JCP")
            ])
        };
        var service = new DividendSourceReconciliationService(repo, probes, market);
        var version = (await service.PreviewAsync("PETR4", "b3", "admin@test.com", default)).Version!;
        await service.ConfirmAsync("PETR4", "b3", "admin@test.com", version, "key", default);

        var second = await market.GetCorporateEventsAsync("PETR4", "10y", CancellationToken.None);
        Assert.Contains(second, e => e.Source == "b3" && e.PaymentDate == "2026-05-20");
        Assert.DoesNotContain(second, e => e.Source == "yahoo" && e.ExDate == "2026-04-23");
    }

    [Fact]
    public async Task SyncOfficial_B3Failure_PreservesAdminChoice()
    {
        var repo = new InMemorySharedMarketRepository();
        var adminEvents = new List<ServerCorporateEvent>
        {
            new("petr-may", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.3131, null, null, null, "BRL", "b3", "JCP")
        };
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4", adminEvents, DateTimeOffset.UtcNow.ToString("O"), "b3", "admin@test.com", DateTimeOffset.UtcNow.ToString("O")));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var b3 = new B3OfficialMarketDataService(new StubHttpClientFactory(new StaticJsonHandler("[]")), cache);
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), cache, repo, b3);
        var sync = new OfficialDividendCacheSyncService(repo, b3, market);

        var synced = await sync.SyncTickerAsync("PETR4", CancellationToken.None);

        Assert.False(synced);
        Assert.Equal("admin@test.com", repo.Peek("PETR4")!.ChosenBy);
        Assert.Equal("2026-05-20", repo.Peek("PETR4")!.Events[0].PaymentDate);
        Assert.Equal(0, repo.SaveCount);
    }

    [Fact]
    public async Task SyncOfficial_B3WithPaymentDate_ReplacesWindowThroughToday()
    {
        const string json = """
            [{"cashDividends":[
              {"isinCode":"BRPETRACNPR6","label":"JRS CAP PROPRIO","rate":"0,31311454000","lastDatePrior":"22/04/2026","paymentDate":"20/05/2026"}
            ]}]
            """;
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4",
            [
                new("petr-old", "PETR4", "dividend", "2018-05-22", "2018-06-10", 0.05, null, null, null, "BRL", "yahoo", "Provento"),
                new("petr-admin", "PETR4", "jcp", "2026-04-23", "2026-05-21", 0.66, null, null, null, "BRL", "yahoo", "Provento")
            ],
            DateTimeOffset.UtcNow.ToString("O"),
            "yahoo",
            "admin@test.com",
            DateTimeOffset.UtcNow.ToString("O")));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var b3 = new B3OfficialMarketDataService(new StubHttpClientFactory(new StaticJsonHandler(json)), cache);
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), cache, repo, b3);
        var sync = new OfficialDividendCacheSyncService(repo, b3, market);

        var synced = await sync.SyncTickerAsync("PETR4", CancellationToken.None);
        var document = repo.Peek("PETR4")!;

        Assert.True(synced);
        Assert.Contains(document.Events, e => e.ExDate == "2018-05-22");
        Assert.Contains(document.Events, e => e.PaymentDate == "2026-05-20" && e.Source == "b3");
        Assert.True(string.IsNullOrWhiteSpace(document.ChosenSource));
    }

    [Fact]
    public async Task Confirm_RefusesSilentCapOverflow()
    {
        var repo = new InMemorySharedMarketRepository();
        var existing = Enumerable.Range(0, 260)
            .Select(i =>
            {
                var day = new DateOnly(2000, 1, 1).AddDays(i);
                return new ServerCorporateEvent(
                    $"old-{i}",
                    "PETR4",
                    "dividend",
                    day.ToString("yyyy-MM-dd"),
                    day.AddDays(10).ToString("yyyy-MM-dd"),
                    0.01 + (i * 0.001),
                    null, null, null, "BRL", "yahoo", "Provento");
            })
            .ToList();
        repo.Seed(new CorporateEventsCacheDocument("PETR4", existing, DateTimeOffset.UtcNow.ToString("O"), null, null, null));
        var incoming = new List<ServerCorporateEvent>
        {
            new("petr-may", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.3131, null, null, null, "BRL", "b3", "JCP")
        };
        var probes = new FakeDividendMarketProbe { B3 = FakeDividendMarketProbe.Ok("b3", incoming) };
        var service = CreateService(repo, probes);

        var preview = await service.PreviewAsync("PETR4", "b3", "admin@test.com", CancellationToken.None);
        Assert.True(preview.ExceedsEventCap);
        var ex = await Assert.ThrowsAsync<DividendReconciliationException>(
            () => service.ConfirmAsync("PETR4", "b3", "admin@test.com", preview.Version ?? "", "key", default));
        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(0, repo.ReplaceCount);
    }

    private static ServerCorporateEvent Cash(int i, string date = "2025-03-01") =>
        new($"e{i}", "PETR4", "dividend", date, "2025-03-20", i + 0.5, null, null, null, "BRL", "b3", "Provento");

    [Fact]
    public async Task CancelledPreviewCannotStageLateProviderReply()
    {
        var repo = new InMemorySharedMarketRepository();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<DividendSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new FakeDividendMarketProbe { Slow = _ => { started.TrySetResult(); return late.Task; } };
        var service = CreateService(repo, probes);
        using var cancel = new CancellationTokenSource();
        var pending = service.PreviewAsync("PETR4", "b3", "actor", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        late.SetResult(FakeDividendMarketProbe.Ok("b3", [Cash(3)]));
        Assert.Empty(repo.Reviews);
        Assert.Equal(0, repo.ReplaceCount);
    }

    [Fact]
    public async Task PartialDeadlineAndLateResponse()
    {
        var repo = new InMemorySharedMarketRepository();
        var late = new TaskCompletionSource<DividendSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new FakeDividendMarketProbe { Slow = _ => late.Task, Brapi = FakeDividendMarketProbe.Ok("brapi", [Cash(1)]) };
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), new MemoryCache(new MemoryCacheOptions()), repo);
        var service = new DividendSourceReconciliationService(repo, probes, market)
            { ProbeBudget = TimeSpan.FromMilliseconds(120), TotalBudget = TimeSpan.FromMilliseconds(300) };
        var result = await service.DiagnoseAsync("PETR4", default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("empty", result.CacheStatus);
        Assert.Equal("timeout", result.Sources[0].Status);
        Assert.Equal("empty", result.Sources[1].Status);
        Assert.Equal("ok", result.Sources[2].Status);
        using var cancel = new CancellationTokenSource(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DiagnoseAsync("PETR4", cancel.Token));
        late.SetResult(FakeDividendMarketProbe.Ok("b3", [Cash(2)]));
        Assert.Empty(result.Sources[0].Events);
        Assert.Equal(0, repo.ReplaceCount);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result.Sources.Append(result.Dump)
            .Select(x => new { x.Source, x.Status, x.ElapsedMs }).Append(new { Source = "cache", Status = result.CacheStatus, ElapsedMs = result.CacheElapsedMs })));
    }

    [Theory]
    [InlineData(249)]
    [InlineData(250)]
    [InlineData(251)]
    public async Task CoverageBoundary(int size)
    {
        var repo = new InMemorySharedMarketRepository();
        var rows = Enumerable.Range(0, size).Select(i => Cash(i)).ToList();
        repo.Seed(new("PETR4", rows.Take(250).ToList(), "v1", null, null, null));
        var service = CreateService(repo, new() { B3 = FakeDividendMarketProbe.Ok("b3", rows) });
        var diagnosis = await service.DiagnoseAsync("PETR4", default);
        Assert.Equal(size, diagnosis.Sources[0].EventCount);
        Assert.Equal(Math.Min(size, 250), diagnosis.Sources[0].Events.Count);
        Assert.Equal(size > 250, diagnosis.Sources[0].Truncated);
        if (size > 250)
        {
            await Assert.ThrowsAsync<DividendReconciliationException>(() => service.PreviewAsync("PETR4", "b3", "a", default));
            Assert.Empty(repo.Reviews);
            Assert.Equal(250, repo.Peek("PETR4")!.Events.Count);
        }
        else Assert.NotNull((await service.PreviewAsync("PETR4", "b3", "a", default)).Version);
    }

    [Fact]
    public async Task VersionBindingExpiryAndReplay()
    {
        var repo = new InMemorySharedMarketRepository();
        var probes = new FakeDividendMarketProbe { B3 = FakeDividendMarketProbe.Ok("b3", [Cash(1)]) };
        var now = DateTimeOffset.UtcNow;
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), new MemoryCache(new MemoryCacheOptions()), repo);
        var service = new DividendSourceReconciliationService(repo, probes, market) { Clock = () => now };
        var first = await service.PreviewAsync("PETR4", "b3", "a", default);
        var other = await service.PreviewAsync("PETR4", "b3", "b", default);
        var calls = probes.ProbeCalls;
        probes.B3 = FakeDividendMarketProbe.Ok("b3", [Cash(5)]);
        Task<DividendReconciliationConfirmResult> Apply(string actor, string version, string key = "one") =>
            service.ConfirmAsync("PETR4", "b3", actor, version, key, default);
        Assert.Equal(403, (await Assert.ThrowsAsync<DividendReconciliationException>(() => Apply("b", first.Version!))).StatusCode);
        var result = await Apply("a", first.Version!);
        Assert.Equal(1.5, result.Cache.Events.Single().AmountPerShare);
        Assert.True((await Apply("a", first.Version!)).Replayed);
        await Assert.ThrowsAsync<DividendReconciliationException>(() => Apply("a", first.Version!, "changed"));
        await Assert.ThrowsAsync<DividendReconciliationException>(() => Apply("b", other.Version!, "other"));
        Assert.Equal(calls, probes.ProbeCalls);
        var expired = await service.PreviewAsync("PETR4", "b3", "a", default);
        now = now.AddMinutes(6);
        await Assert.ThrowsAsync<DividendReconciliationException>(() => Apply("a", expired.Version!, "two"));
        Assert.Equal(1, repo.ReplaceCount);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task LocalDividendWindow()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder {
            ProjectId = "demo-div-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        await repo.ReplaceCorporateEventsCacheDocumentAsync("PETR4", [Cash(0,"2019-01-01"),Cash(1),Cash(2,"2099-01-01")], null, default);
        var probes = new FakeDividendMarketProbe { B3 = FakeDividendMarketProbe.Ok("b3", [Cash(4)]) };
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), new MemoryCache(new MemoryCacheOptions()), repo);
        var service = new DividendSourceReconciliationService(repo, probes, market);
        async Task<string> Stage(string actor) => (await service.PreviewAsync("PETR4","b3",actor,default)).Version!;
        var versions = await Task.WhenAll(Stage("a"),Stage("b"));
        async Task<bool> Apply(int i)
        {
            try { await service.ConfirmAsync("PETR4","b3",i==0?"a":"b",versions[i],"key"+i,default); return true; }
            catch (DividendReconciliationException ex) when (ex.StatusCode == 409) { return false; }
        }
        var results = await Task.WhenAll(Apply(0),Apply(1));
        Assert.Single(results, x => x);
        int winner = Array.IndexOf(results,true);
        Assert.True(await Apply(winner));
        Assert.Equal(new[] {"e2","e4","e0"},(await repo.ReadDividendBaseAsync("PETR4",default))!.Events.Select(x=>x.Id));
        await repo.RestoreDividendWindowAsync("PETR4",versions[winner],default);
        Assert.Equal(new[] {"e2","e1","e0"},(await repo.ReadDividendBaseAsync("PETR4",default))!.Events.Select(x=>x.Id));
        await Assert.ThrowsAsync<DividendReconciliationException>(()=>repo.RestoreDividendWindowAsync("PETR4",versions[winner],default));
    }

    private static DividendSourceReconciliationService CreateService(
        InMemorySharedMarketRepository repo,
        FakeDividendMarketProbe probes)
    {
        var memory = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(new StubHttpClientFactory(new DelayHandler(TimeSpan.Zero)), memory, repo);
        return new DividendSourceReconciliationService(repo, probes, market);
    }
}

public sealed class AdminDividendHttpTests
{
    internal const string JwtSecret = "comprei-no-topo-test-secret-key-32b";

    [Fact]
    public async Task Sources_Unauthenticated_Returns401()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/admin/market/dividends/PETR4/sources");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Sources_NonAdmin_Returns403WithoutProbing()
    {
        var probes = new FakeDividendMarketProbe();
        await using var factory = CreateFactory(probes);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken("user@test.com", admin: false));

        var response = await client.GetAsync("/api/v1/admin/market/dividends/PETR4/sources");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, probes.ProbeCalls);
    }

    [Fact]
    public async Task Sources_Admin_ReturnsSourcesDumpAndCache()
    {
        var repo = new InMemorySharedMarketRepository();
        repo.Seed(new CorporateEventsCacheDocument(
            "PETR4",
            [new("petr-cache", "PETR4", "jcp", "2026-04-23", null, 0.66, null, null, null, "BRL", "yahoo", "Provento")],
            DateTimeOffset.UtcNow.AddDays(-4).ToString("O"),
            null, null, null));
        var probes = new FakeDividendMarketProbe
        {
            B3 = new DividendSourceProbeResult("b3", "timeout", 12011, 0, 0, null, null, "Timeout ao ler a B3.", [], true),
            Yahoo = FakeDividendMarketProbe.Ok("yahoo",
            [
                new("petr-yahoo", "PETR4", "jcp", "2026-04-23", null, 0.66, null, null, null, "BRL", "yahoo", "Provento")
            ]),
            Dump = FakeDividendMarketProbe.Ok("dump",
            [
                new("petr-dump", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.31, null, null, null, "BRL", "dump", "JCP")
            ])
        };

        await using var factory = CreateFactory(probes, repo);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken("admin@test.com", admin: true));

        var response = await client.GetAsync("/api/v1/admin/market/dividends/PETR4/sources");
        var json = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"ticker\":\"PETR4\"", json.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timeout", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dump", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cache", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, repo.SaveCount);
    }

    [Fact]
    public async Task ConfirmRequiresAdminAndVersionAndSupportsPause()
    {
        var repo = new InMemorySharedMarketRepository();
        var probes = new FakeDividendMarketProbe();
        await using var host = CreateFactory(probes, repo);
        const string path = "/api/v1/admin/market/dividends/PETR4/";
        var body = new { chosenSource = "b3", acceptEventCap = true };
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("user@test.com", false));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path+"confirm", body)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path+"confirm", body)).StatusCode);
        await using var paused = host.WithWebHostBuilder(b => b.UseSetting("Market:PauseDividendConfirm", "true"));
        using var read = paused.CreateClient();
        read.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await read.PostAsJsonAsync(path+"confirm",body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await read.GetAsync(path+"sources")).StatusCode);
        Assert.Equal(0, repo.ReplaceCount);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        FakeDividendMarketProbe? probes = null,
        InMemorySharedMarketRepository? repo = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "admin@test.com,user@test.com");
            builder.UseSetting("Security:AdminEmails", "admin@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<CompreiNoTopo.Infrastructure.Auth.IAccountStatus, ActiveAccount>();
                if (repo is not null)
                {
                    services.RemoveAll<ISharedMarketRepository>();
                    services.AddSingleton<ISharedMarketRepository>(repo);
                }

                if (probes is not null)
                {
                    services.RemoveAll<IDividendMarketProbe>();
                    services.AddSingleton<IDividendMarketProbe>(probes);
                }
            });
        });
    }

    internal static string MintToken(string email, bool admin, string? scopes = null, int minutes = 60)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, email),
            new(JwtRegisteredClaimNames.Email, email),
            new("email_verified", "true"),
            new("scope", scopes ?? (admin ? "admin:write portfolio:read" : "portfolio:read portfolio:write ai:analyze market:read")),
            new("client_id","comprei-no-topo-flutter"),
            new("token_use","access"),
            new("auth_time",DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds().ToString()),
            new("role", "investor")
        };
        if (admin) claims.Add(new Claim("role", "admin"));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        var token = new JwtSecurityToken(
            issuer: "comprei-no-topo-oauth",
            audience: "comprei-no-topo-api",
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-5),
            expires: DateTime.UtcNow.AddMinutes(minutes),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
