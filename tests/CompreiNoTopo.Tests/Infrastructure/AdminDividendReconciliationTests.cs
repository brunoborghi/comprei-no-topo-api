using System.IdentityModel.Tokens.Jwt;
using System.Net;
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

        var preview = await service.PreviewAsync("TRXF11", "cvm", CancellationToken.None);

        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-10", StringComparison.Ordinal));
        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-11", StringComparison.Ordinal));
        Assert.Contains(preview.UnreplacedExits, e => e.ExDate.StartsWith("2026-12", StringComparison.Ordinal));
        Assert.Contains(preview.ProposedEvents, e => e.Kind == "split");
        Assert.Equal(0, repo.ReplaceCount);
        Assert.Equal(5, repo.Peek("TRXF11")!.Events.Count);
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
            () => service.ConfirmAsync("PETR4", "yahoo", "admin@test.com", false, CancellationToken.None));
        Assert.Contains("vazia", empty.Message, StringComparison.OrdinalIgnoreCase);

        var result = await service.ConfirmAsync("PETR4", "b3", "admin@test.com", false, CancellationToken.None);

        Assert.Contains(result.Cache.Events, e => e.ExDate == "2018-05-22");
        Assert.Equal("b3", result.Cache.ChosenSource);
        Assert.Equal("admin@test.com", result.Cache.ChosenBy);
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
        await service.ConfirmAsync("PETR4", "b3", "admin@test.com", false, CancellationToken.None);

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

        var preview = await service.PreviewAsync("PETR4", "b3", CancellationToken.None);
        Assert.True(preview.ExceedsEventCap);
        var ex = await Assert.ThrowsAsync<DividendReconciliationException>(
            () => service.ConfirmAsync("PETR4", "b3", "admin@test.com", false, CancellationToken.None));
        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(0, repo.ReplaceCount);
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
    private const string JwtSecret = "comprei-no-topo-test-secret-key-32b";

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

    private static string MintToken(string email, bool admin)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, email),
            new(JwtRegisteredClaimNames.Email, email),
            new("email_verified", "true"),
            new("role", "investor")
        };
        if (admin) claims.Add(new Claim("role", "admin"));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        var token = new JwtSecurityToken(
            issuer: "comprei-no-topo-oauth",
            audience: "comprei-no-topo-api",
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
