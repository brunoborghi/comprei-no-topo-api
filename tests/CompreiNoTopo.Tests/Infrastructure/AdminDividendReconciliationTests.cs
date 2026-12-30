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

    private static ServerCorporateEvent Cash(int i, string date = "2025-03-01") =>
        new($"e{i}", "PETR4", "dividend", date, "2025-03-20", i + 0.5, null, null, null, "BRL", "b3", "Provento");

    [Fact]
    public async Task CancelledDiagnosisIgnoresLateProviderReply()
    {
        var repo = new InMemorySharedMarketRepository();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<DividendSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new FakeDividendMarketProbe { Slow = _ => { started.TrySetResult(); return late.Task; } };
        var service = CreateService(repo, probes);
        using var cancel = new CancellationTokenSource();
        var pending = service.DiagnoseAsync("PETR4", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        late.SetResult(FakeDividendMarketProbe.Ok("b3", [Cash(3)]));
        Assert.Equal(0, repo.SaveCount);
    }

    [Fact]
    public async Task PartialDeadlineAndLateResponse()
    {
        var repo = new InMemorySharedMarketRepository();
        var late = new TaskCompletionSource<DividendSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Under instrumentation, scheduling the first cache read alone can exceed 120 ms.
        // Use the real probe budget and hold only B3 until the deadline.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new FakeDividendMarketProbe
        {
            Slow = _ => { started.TrySetResult(); return late.Task; },
            Brapi = FakeDividendMarketProbe.Ok("brapi", [Cash(1)])
        };
        var service = CreateService(repo, probes);
        var result = await service.DiagnoseAsync("PETR4", default).WaitAsync(service.TotalBudget);
        Assert.True(started.Task.IsCompletedSuccessfully);
        Assert.Equal("empty", result.CacheStatus);
        Assert.Equal("timeout", result.Sources[0].Status);
        Assert.Equal("empty", result.Sources[1].Status);
        Assert.Equal("ok", result.Sources[2].Status);
        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var second = service.DiagnoseAsync("PETR4", cancel.Token);
        await started.Task.WaitAsync(service.ProbeBudget);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(2)));
        late.SetResult(FakeDividendMarketProbe.Ok("b3", [Cash(2)]));
        Assert.Empty(result.Sources[0].Events);
        Assert.Equal(0, repo.SaveCount);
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
        Assert.Equal(size > 250 ? "partial" : "ok", diagnosis.Sources[0].Status);
        Assert.Equal(Math.Min(size, 250), repo.Peek("PETR4")!.Events.Count);
        Assert.Equal(0, repo.SaveCount);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task HistoricalChoiceAndRestorationRemainReadableAfterRetirement()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder
        {
            ProjectId = "demo-div-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestoreSharedMarketRepository(new FirestoreDbFactory(db));
        var published = new[] { Cash(2, "2099-01-01"), Cash(4), Cash(0, "2019-01-01") };
        var before = new CorporateEventsCacheDocument("PETR4", [Cash(1)], "old", "yahoo", null, "old");
        // Stored by the previous API. Use its serialized shape without recreating the retired writer.
        var legacy = new
        {
            Preview = new { WindowStart = "2025-01-01", WindowEnd = "2025-12-31", ProposedEvents = published },
            Author = "author",
            Before = before,
            Key = "old-key",
            AppliedAt = "applied"
        };
        await repo.PublishOfficialEventsAsync("PETR4", published, null, new("b3", "author", "applied"), default);
        var ticker = db.Collection("market").Document("shared").Collection("corporateEvents").Document("PETR4");
        var review = ticker.Collection("reviews").Document("version");
        await review.SetAsync(new { review = System.Text.Json.JsonSerializer.Serialize(legacy), previousActor = "old-author" });
        var receipt = ticker.Collection("confirmations").Document("receipt");
        await receipt.SetAsync(new { version = "version" });
        var receiptRevision = (await receipt.GetSnapshotAsync()).UpdateTime;

        using var memory = new MemoryCache(new MemoryCacheOptions());
        using var handler = new StaticJsonHandler("""{"code":"PETR","cashDividends":[]}""");
        var clients = new StubHttpClientFactory(handler);
        var b3 = new B3OfficialMarketDataService(clients, memory);
        var sync = new OfficialDividendCacheSyncService(repo, b3, new MarketProxyService(clients, memory, repo, b3));
        var baseline = await repo.ReadDividendBaseAsync("PETR4", default);
        Assert.True(await sync.HasAdminChoiceAsync("PETR4", default));
        Assert.True(await sync.SyncTickerAsync("PETR4", default));
        Assert.Equal(baseline!.Revision, (await repo.ReadDividendBaseAsync("PETR4", default))!.Revision);
        Assert.Equal(receiptRevision, (await receipt.GetSnapshotAsync()).UpdateTime);

        await repo.RestoreDividendWindowAsync("PETR4", "version", default);
        var restored = await repo.ReadDividendBaseAsync("PETR4", default);
        Assert.Equal("yahoo", restored!.ChosenSource);
        Assert.Equal(new[] { "e2", "e1", "e0" }, restored.Events.Select(x => x.Id));
        Assert.Equal(receiptRevision, (await receipt.GetSnapshotAsync()).UpdateTime);
        await Assert.ThrowsAsync<DividendReconciliationException>(() =>
            repo.RestoreDividendWindowAsync("PETR4", "version", default));
    }

    private static DividendSourceReconciliationService CreateService(
        InMemorySharedMarketRepository repo,
        FakeDividendMarketProbe probes) => new(repo, probes);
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

    [Theory]
    [InlineData("/api/v1/admin/market/dividends/PETR4/preview")]
    [InlineData("/api/v1/admin/market/dividends/PETR4/confirm")]
    [InlineData("/api/v1/admin/market/dumps/ingest")]
    [InlineData("/api/market/dumps/ingest")]
    [InlineData("/api/v1/admin/market/snapshots/refresh")]
    public async Task RetiredCommandsAuthorizeBeforeReturningGoneWithoutReadingOrWriting(string path)
    {
        var repo = new InMemorySharedMarketRepository();
        var probes = new FakeDividendMarketProbe();
        await using var host = CreateFactory(probes, repo);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(path, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("user@test.com", false));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true, "portfolio:read"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        using var payload = new StringContent("{incomplete", Encoding.UTF8, "application/json");
        using var malformed = await client.PostAsync(path, payload);
        Assert.Equal(HttpStatusCode.Gone, malformed.StatusCode);
        Assert.Empty(await malformed.Content.ReadAsByteArrayAsync());
        Assert.True(malformed.Headers.CacheControl?.NoStore);
        using var command = await client.PostAsJsonAsync(path, new { chosenSource = "b3", fileName = "quotes-5y.jsonl" });
        Assert.Equal(HttpStatusCode.Gone, command.StatusCode);
        if (path.EndsWith("/ingest", StringComparison.Ordinal))
        {
            using var binary = new ByteArrayContent([0x50, 0x4b, 0x03, 0x04]);
            binary.Headers.ContentType = new("application/octet-stream");
            Assert.Equal(HttpStatusCode.Gone, (await client.PostAsync(path, binary)).StatusCode);
        }
        Assert.Equal(0, probes.ProbeCalls);
        Assert.Equal(0, repo.SaveCount);
        Assert.Equal(0, repo.SnapshotWrites);
    }

    [Fact]
    public async Task CatalogCurationRemainsRestrictedAndIndependentOfRetiredCommands()
    {
        const string path = "/api/v1/admin/market/catalog/petr4";
        var repo = new InMemorySharedMarketRepository();
        await using var host = CreateFactory(repo: repo);
        using var client = host.CreateClient();
        var entry = new { name = "Exemplo", assetClass = "Ações BR", sector = "Energia", currency = "brl" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(path, entry)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("user@test.com", false));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, entry)).StatusCode);
        Assert.Empty(repo.CatalogWrites);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, entry)).StatusCode);
        var stored = Assert.Single(repo.CatalogWrites);
        Assert.Equal("PETR4", stored.Ticker);
        Assert.Equal("BRL", stored.Currency);
        Assert.Equal(0, repo.SaveCount);
        Assert.Equal(0, repo.SnapshotWrites);
    }

    [Theory]
    [InlineData("/api/v1/intelligence/dumps/status", false)]
    [InlineData("/api/market/dumps/status", false)]
    [InlineData("/api/v1/admin/system/status", true)]
    public async Task DiagnosticsRemainProtectedAndReadable(string path, bool admin)
    {
        var repo = new InMemorySharedMarketRepository();
        await using var host = CreateFactory(repo: repo);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("user@test.com", false));
        if (admin)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        }
        using var result = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Contains("\"totalSupported\":8", await result.Content.ReadAsStringAsync());
        Assert.Equal(0, repo.SnapshotWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SystemStatusShowsTheUseOfBrapiWithoutTheKey(bool unknown)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var repo = new InMemorySharedMarketRepository
        {
            Spend = new(today, 41, 7) { Month = new(498_000, 500_000, DateTimeOffset.UtcNow) },
            SpendFails = unknown
        };
        await using var host = CreateFactory(repo: repo);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        using var body = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/v1/admin/system/status"));
        var brapi = body.RootElement.GetProperty("brapi");
        Assert.Equal(["configured", "day", "sent", "dailyLimit", "monthRemaining", "monthLimit", "monthReset", "pausedUntil"],
            brapi.EnumerateObject().Select(p => p.Name));
        // Not knowing is not zero.
        Assert.Equal(unknown ? "null" : "41", brapi.GetProperty("sent").GetRawText());
        Assert.Equal(unknown ? "null" : "498000", brapi.GetProperty("monthRemaining").GetRawText());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, brapi.GetProperty("pausedUntil").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SystemStatusWarnsOfAChangeOfCodeTheLedgerDoesNotKnow(bool collected)
    {
        var repo = new InMemorySharedMarketRepository();
        if (collected) await repo.SaveSharedListAsync("renames", new(new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
            ["[{\"OldSymbol\":\"OLDA3\",\"NewSymbol\":\"NEWA3\",\"EffectiveDate\":\"2026-02-03\",\"ConversionRatio\":null}]"]), default);
        await using var host = CreateFactory(repo: repo);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", MintToken("admin@test.com", true));
        using var body = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/v1/admin/system/status"));
        Assert.Equal(collected
            ? "{\"checkedAt\":\"2026-12-30T12:00:00.0000000Z\",\"pending\":[{\"oldSymbol\":\"OLDA3\",\"newSymbol\":\"NEWA3\",\"effectiveDate\":\"2026-02-03\",\"conversionRatio\":null}]}"
            : "{\"checkedAt\":null,\"pending\":null}", body.RootElement.GetProperty("tickerRenames").GetRawText());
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
