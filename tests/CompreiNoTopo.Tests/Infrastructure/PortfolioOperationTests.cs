using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    private static readonly AddTransactionRequest Buy = new("2025-01-01", "Negociação", "Compra",
        "SYN3", "Ações BR", 1, 10, 10, Notes: "PRIVATE_FIXTURE");
    private const string Base = "/api/v1/portfolio/";

    internal static WebApplicationFactory<Program> Host(FirestorePortfolioRepository repo) =>
        Host(services => services.AddSingleton(repo));

    private static WebApplicationFactory<Program> Host(PortfolioUseCasesTests.FakePortfolioRepository repo) =>
        Host(services =>
        {
            services.AddSingleton<IPortfolioReader>(repo);
            services.AddSingleton<IPortfolioCommitter>(repo);
            services.AddSingleton<IPortfolioProjection>(repo);
            services.AddSingleton<IOperationReceipts>(repo);
            services.AddSingleton<IImportProgress>(repo);
            services.AddSingleton<IPortfolioRecovery>(repo);
            services.AddSingleton<IClassTargets>(repo);
        });

    private static WebApplicationFactory<Program> Host(Action<IServiceCollection> configure) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<CompreiNoTopo.Infrastructure.Auth.IAccountStatus, ActiveAccount>();
                services.AddSingleton<ISharedMarketRepository>(new InMemorySharedMarketRepository());
                configure(services);
                services.ConfigureHttpClientDefaults(client =>
                    client.ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler()));
            });
        });

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string email = "user@test.com")
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, false));
        return client;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string key, long revision,
        AddTransactionRequest? body = null, string? delete = null)
    {
        using var request = new HttpRequestMessage(delete == null ? HttpMethod.Post : HttpMethod.Delete,
            Base + "transactions" + (delete == null ? "" : "/" + delete));
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Expected-Revision", revision.ToString());
        if (delete == null) request.Content = JsonContent.Create(body ?? Buy);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Receipt(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("signature", text);
        Assert.True(response.IsSuccessStatusCode, response.StatusCode + " " + text);
        return JsonSerializer.Deserialize<JsonElement>(text).GetProperty("receipt");
    }

    [Fact]
    public async Task ReturnsRevisionIsPrivateAndReadOnly()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var basis = await repo.ReadCompleteAsync("test", default);
        var summary = CompreiNoTopo.Domain.Services.PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [], []);
        var prior = summary.Returns! with { Revision = "prior" };
        await repo.CommitAsync(basis, [], null, [], summary with { PriorReturns = prior }, default);
        var revision = repo.Revision;
        using var host = Host(repo);
        using var client = Client(host);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Base + "?returnsRevision=prior")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "?returnsRevision=other")).StatusCode);
        var response = await client.GetAsync(Base + "?returnsRevision=prior");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var selected = payload.GetProperty("consolidatedSummary");
        Assert.Equal("prior", selected.GetProperty("returns").GetProperty("revision").GetString());
        Assert.False(selected.TryGetProperty("priorReturns", out _));
        Assert.Equal(revision, repo.Revision);
        Assert.NotEqual("prior", repo.Summary!.Returns!.Revision);
    }

    [Fact]
    public async Task ReplayConflictCancellationAndOwnerIsolation()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        var first = await Receipt(await Send(client, "op-A", 17));
        var replay = await Receipt(await Send(client, "op-A", 17));
        Assert.Equal(first.GetRawText(), replay.GetRawText());
        Assert.Single(repo.Transactions);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "op-A", 17, Buy with { Notes = "changed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "op-A", 18)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "stale", 17)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(client, "invalid.key", 18)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(host, "admin@test.com").GetAsync(Base + "operations/op-A")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync(Base + "operations/op-A")).StatusCode);
        var query = await client.GetAsync(Base + "operations/op-A");
        Assert.True(query.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("PRIVATE_FIXTURE", await query.Content.ReadAsStringAsync());
        Assert.Equal(first.GetRawText(), (await Receipt(query)).GetRawText());
        var cancel = await Receipt(await client.DeleteAsync(Base + "operations/op-C"));
        Assert.Equal("cancelled", cancel.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "op-C", 18)).StatusCode);
        Assert.Equal(first.GetRawText(), (await Receipt(await client.DeleteAsync(Base + "operations/op-A"))).GetRawText());
        Assert.Single(repo.Transactions);
        Assert.True((await client.PostAsJsonAsync(Base + "transactions", Buy)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task RollbackAllowsRecoveryAndBlocksNewWrites()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var original = Host(repo);
        var receipt = await Receipt(await Send(Client(original), "before", 17));
        using var rollback = original.WithWebHostBuilder(builder => builder.UseSetting("Portfolio:PauseTransactions", "true"));
        using var client = Client(rollback);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, "after", 18)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, "remove", 18, delete: "id")).StatusCode);
        Assert.Equal(receipt.GetRawText(), (await Receipt(await client.GetAsync(Base + "operations/before"))).GetRawText());
        Assert.Single(repo.Transactions);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task LocalEmulatorConcurrentCommitAndRestart()
    {
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"),
            new[] { "127.0.0.1:18581", "127.0.0.1:18587" });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-ops-" + Guid.NewGuid().ToString("N")[..12],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        using var initial = Host(new FirestorePortfolioRepository(db));
        using var client = Client(initial);
        var results = await Task.WhenAll(Send(client, "op-A", 0), Send(client, "op-A", 0));
        var receipts = await Task.WhenAll(results.Select(Receipt));
        Assert.Equal(receipts[0].GetRawText(), receipts[1].GetRawText());
        var repository = new FirestorePortfolioRepository(db);
        using var restarted = Host(repository);
        using var next = Client(restarted);
        var state = await Receipt(await next.GetAsync(Base + "operations/op-A"));
        Assert.Equal(receipts[0].GetRawText(), state.GetRawText());
        var b = await Receipt(await Send(next, "op-B", 1));
        Assert.NotEqual(state.GetProperty("transactionId").GetString(), b.GetProperty("transactionId").GetString());
        var id = b.GetProperty("transactionId").GetString()!;
        var del = await Receipt(await Send(next, "remove", 2, delete: id));
        Assert.Equal(del.GetRawText(), (await Receipt(await Send(next, "remove", 2, delete: id))).GetRawText());
        var sale = Buy with { Type = "Venda", Date = "2025-01-02" };
        var sales = await Task.WhenAll(Send(next, "sell-A", 3, sale), Send(next, "sell-B", 3, sale));
        Assert.Single(sales, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Single(sales, x => x.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(next, "oversell", 4, sale)).StatusCode);
        var snapshot = await next.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal(2, snapshot.GetProperty("transactions").GetArrayLength());
        Assert.Equal(4, snapshot.GetProperty("coverage").GetProperty("revision").GetInt64());
        Assert.Empty(snapshot.GetProperty("assets").EnumerateArray());
        using var other = Client(restarted, "admin@test.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(Base + "operations/op-A")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Send(other, "op-A", 0)).StatusCode);
        var cancelled = await Receipt(await next.DeleteAsync(Base + "operations/abandon"));
        Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(next, "abandon", 4)).StatusCode);
        var uid = snapshot.GetProperty("ownerId").GetString()!;
        var operation = db.Collection("users").Document(uid).Collection("operations").Document("op-A");
        await operation.UpdateAsync("recordedAt", DateTimeOffset.UtcNow.AddDays(-8).ToString("O"));
        Assert.Equal(HttpStatusCode.Gone, (await next.GetAsync(Base + "operations/op-A")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await Send(next, "op-A", 0)).StatusCode);
        Assert.Equal(4, (await repository.ReadCompleteAsync(uid, default)).Coverage!.Revision);
    }
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_ISOLATION_24")]
    public async Task TransferIsolationAcrossHttpSessions()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-fence-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var store = new FirestorePortfolioRepository(db, () => 7);
        var interrupted = new FirestorePortfolioRepository(db, () => 7)
        {
            AfterTransferPart = (_, _) => throw new IOException()
        };
        using var host = Host(store);
        using var first = Client(host);
        using var second = Client(host);
        using var other = Client(host, "admin@test.com");
        using var anonymous = host.CreateClient();
        await Receipt(await Send(first, "fenced", 0));
        var uid = (await first.GetFromJsonAsync<JsonElement>(Base)).GetProperty("ownerId").GetString()!;
        var basis = await store.ReadCompleteAsync(uid, default);
        var id = basis.Coverage!.ResetPreview!;
        async Task Locked(string phase)
        {
            foreach (var endpoint in new[] { "", "ledger", "tax-report", "export?format=csv" })
            {
                using var response = await second.GetAsync(Base + endpoint);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
                Assert.DoesNotContain("PRIVATE_FIXTURE", await response.Content.ReadAsStringAsync());
            }
            var path = Base + "reset/" + id;
            Assert.Equal(phase, (await first.GetFromJsonAsync<JsonElement>(path)).GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
            Assert.Empty((await other.GetFromJsonAsync<JsonElement>(Base)).GetProperty("transactions").EnumerateArray());
            await store.RunMaintenanceAsync(true, false, Console.WriteLine, default);
        }
        await Assert.ThrowsAsync<IOException>(() => interrupted.ResetPortfolioCollectionsAsync(basis, default));
        await Locked("clearing");
        Assert.Empty((await second.GetFromJsonAsync<JsonElement>(Base)).GetProperty("transactions").EnumerateArray());
        await Assert.ThrowsAsync<IOException>(() => interrupted.RestoreAsync(uid, id, default));
        await Locked("restoring");
        Assert.Single((await second.GetFromJsonAsync<JsonElement>(Base)).GetProperty("transactions").EnumerateArray());
        using var export = await second.GetAsync(Base + "export?format=csv");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.True(export.Headers.CacheControl is { Private: true, NoStore: true });
    }

    [Trait("Category", "Integration"), Trait("Suite", "Recovery")]
    [IntegrationFact("TEST_BACKUP")]
    public Task ResetHttpRecovery() => CheckHttpRecoveryAsync(false);

    [Trait("Category", "Integration"), Trait("Suite", "Layout")]
    [IntegrationFact("TEST_BACKUP")]
    public Task ConvertedResetHttpRecovery() => CheckHttpRecoveryAsync(true);

    private static async Task CheckHttpRecoveryAsync(bool converted)
    {
        Assert.Equal(converted ? "127.0.0.1:18591" : "127.0.0.1:18585", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            DatabaseId = "acceptance-p0",
            ProjectId = "demo-reset-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        using var host = Host(new FirestorePortfolioRepository(db, () => 7));
        using var client = Client(host);
        var jan = Buy with { Notes = "" };
        var receipt = await Receipt(await Send(client, "before", 0, jan));
        if (converted)
            await new FirestorePortfolioRepository(db).ConvertLedgerAsync("user@test.com", 1, true, true, default);
        await Receipt(await Send(client, "feb", 1, jan with { Date = "2025-02-03" }));
        var before = await client.GetFromJsonAsync<CompreiNoTopo.Domain.Entities.PortfolioSnapshot>(Base);
        var coverage = (await client.GetFromJsonAsync<JsonElement>(Base)).GetProperty("coverage");
        Assert.True(coverage.GetProperty("resetEnabled").GetBoolean());
        var id = coverage.GetProperty("resetPreview").GetString();
        var path = Base + "reset/" + id;
        var restore = path + "/restore";
        var body = new ResetPortfolioRequest("ZERAR");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Base + "reset", body)).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, Base + "reset") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", id);
        request.Headers.Add("X-Expected-Revision", "2");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var restarted = Host(new FirestorePortfolioRepository(db));
        using var next = Client(restarted);
        using var other = Client(restarted, "admin@test.com");
        using var anonymous = restarted.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        var status = await next.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("cleared", status.GetProperty("status").GetString());
        Assert.Equal(id, (await next.GetFromJsonAsync<JsonElement>(Base)).GetProperty("coverage").GetProperty("restoreId").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await next.PostAsJsonAsync(restore, body)).StatusCode);
        var confirm = new ResetPortfolioRequest("RESTAURAR");
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync(restore, confirm)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await next.PostAsJsonAsync(restore, confirm)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await next.PostAsJsonAsync(restore, confirm)).StatusCode);
        Assert.Equal(receipt.GetRawText(), (await Receipt(await next.GetAsync(Base + "operations/before"))).GetRawText());
        Assert.Equal(receipt.GetRawText(), (await Receipt(await Send(next, "before", 0, jan))).GetRawText());
        var after = await next.GetFromJsonAsync<CompreiNoTopo.Domain.Entities.PortfolioSnapshot>(Base);
        Assert.Equal(4, after!.Coverage!.Revision);
        Assert.Equal(2, after.Transactions.Count);
        Assert.Equal(before!.Transactions.OrderBy(t => t.Id), after.Transactions.OrderBy(t => t.Id));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var snapshot in new[] { before, after })
        {
            Assert.Equal(2d, Assert.Single(snapshot.Assets).Quantity);
            Assert.Equal(20d, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
            var ledger = LedgerQuery.Build(snapshot, snapshot.OwnerId, new(2025, 2, 28), new());
            Assert.Equal(20m, ledger.KnownAmountBrl);
            if (Environment.GetEnvironmentVariable("ACCEPTANCE_BACKUP") is { } folder)
                await File.WriteAllTextAsync(Path.Combine(folder, $"23-restore-{ledger.Revision}.json"),
                    JsonSerializer.Serialize(new { snapshot, ledger }, options));
        }
    }
    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_IMPORT")]
    public async Task ImportRecoveryHttp()
    {
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"),
            new[] { "127.0.0.1:18586", "127.0.0.1:18587" });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-import-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestorePortfolioRepository(db);
        using var host = Host(repo);
        using var client = Client(host);
        const string path = Base + "imports/fileA";
        ImportBatch Batch(int index) => new(1, 850, index, index, Enumerable.Range(index * 400 + 1,
            index == 2 ? 50 : 400).Select(i => new ImportLine(i, i == 1 ? "include" : "distinct", Buy)).ToList());
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        var first = Batch(0);
        var second = Batch(1);
        var last = Batch(2);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, first)).StatusCode);
        var bad = Batch(1);
        bad.Rows[0] = new(401, "distinct", Buy with { Date = "2025-02-30" });
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, bad)).StatusCode);
        Assert.Equal(400, (await client.GetFromJsonAsync<ImportProgress>(path))!.Confirmed);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, last)).StatusCode);
        using (var interrupted = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IStartupFilter>(new DropSuccessfulReply()))))
        {
            interrupted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            using var lost = Client(interrupted);
            Assert.True(lost.BaseAddress!.IsLoopback);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => lost.PostAsJsonAsync(path, second));
        }
        using var restart = Host(new FirestorePortfolioRepository(db));
        using var next = Client(restart);
        using var other = Client(restart, "admin@test.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        var progress = (await next.GetFromJsonAsync<ImportProgress>(path))!;
        Assert.Equal(800, progress.Confirmed);
        Assert.Equal(50, progress.Remaining);
        Assert.Equal(2, progress.Batches.Count);
        // The second response was lost. Retry its exact payload through the restarted host.
        var replay = await next.PostAsJsonAsync(path, second);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(progress.Batches[1], await replay.Content.ReadFromJsonAsync<ImportReceipt>());
        Assert.Equal(progress.Batches, (await next.GetFromJsonAsync<ImportProgress>(path))!.Batches);
        Assert.Equal(HttpStatusCode.OK, (await next.PostAsJsonAsync(path, first)).StatusCode);
        first.Rows[0] = new(1, "include", Buy with { Quantity = 2 });
        Assert.Equal(HttpStatusCode.Conflict, (await next.PostAsJsonAsync(path, first)).StatusCode);
        using var paused = restart.WithWebHostBuilder(b => b.UseSetting("Portfolio:PauseImports", "true"));
        using var stop = Client(paused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await stop.PostAsJsonAsync(path, last)).StatusCode);
        Assert.Equal(800, (await stop.GetFromJsonAsync<ImportProgress>(path))!.Confirmed);
        Assert.Equal(HttpStatusCode.OK, (await next.PostAsJsonAsync(path, last)).StatusCode);
        var complete = (await next.GetFromJsonAsync<ImportProgress>(path))!;
        Assert.Equal(850, complete.Confirmed);
        Assert.Equal(0, complete.Remaining);
        Assert.Equal(3, complete.Revision);
        Assert.Equal(progress.Batches, complete.Batches.Take(2));
        Assert.Equal(3, complete.Batches.Select(batch => batch.Digest).Distinct().Count());
        var delayed = await client.PostAsJsonAsync(path, last);
        Assert.Equal(HttpStatusCode.OK, delayed.StatusCode);
        Assert.Equal(complete.Batches[2], await delayed.Content.ReadFromJsonAsync<ImportReceipt>());
        var portfolio = await next.GetFromJsonAsync<JsonElement>(Base);
        var uid = portfolio.GetProperty("ownerId").GetString()!;
        var snapshot = await repo.ReadCompleteAsync(uid, default);
        Assert.Equal(850, snapshot.Assets.Single().Quantity);
        Assert.Equal(8500, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
        var export = new ExportPortfolioUseCase(repo);
        var csv = (await export.ExecuteAsync(uid, "csv", default)).Content;
        Assert.Equal(851, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        var json = JsonDocument.Parse((await export.ExecuteAsync(uid, "json", default)).Content);
        Assert.Equal(8500, json.RootElement.GetProperty("transactions").EnumerateArray().Sum(x => x.GetProperty("totalBrl").GetDouble()));

        await Receipt(await Send(client, "after-import", complete.Revision, Buy with { Date = "2025-01-02" }));
        var stale = await next.PostAsJsonAsync(path, last);
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal(complete.Batches[2], await stale.Content.ReadFromJsonAsync<ImportReceipt>());
        var edited = await repo.ReadCompleteAsync(uid, default);
        Assert.Equal(4, edited.Coverage!.Revision);
        Assert.Equal(851, edited.Transactions.Count);
        Assert.Equal(8510, edited.ConsolidatedSummary!.TotalInvestedBrl);
    }

    // Abort a real loopback socket only once the endpoint has committed and starts its 200 response.
    private sealed class DropSuccessfulReply : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, invoke) =>
            {
                context.Response.OnStarting(() =>
                {
                    if (context.Response.StatusCode == 200) context.Abort();
                    return Task.CompletedTask;
                });
                await invoke();
            });
            next(app);
        };
    }

    [Fact]
    public async Task ImportDecisionsAndInvalidLines()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var useCase = new ImportBatchUseCase(repo, repo, repo);
        var row = new ImportLine(1, "include", Buy);
        var second = row with { Position = 2 };
        Task<ImportReceipt> Apply(ImportLine a, ImportLine b) =>
            useCase.ExecuteAsync("uid-1", "file", new(1, 2, 0, 17, [a, b]), default);
        foreach (var invalid in new[] { Buy with { Currency = "EUR" }, Buy with { FeesBrl = -1 },
            Buy with { TotalBrl = -10 }, Buy with { Quantity = -1 }, Buy with { Date = "2025-02-29" } })
            await Assert.ThrowsAsync<PortfolioConflictException>(() => Apply(row with { Transaction = invalid }, second with { Decision = "distinct" }));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => Apply(row, second));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => Apply(row, row));
        var external = Buy with { ExternalId = "same" };
        await Assert.ThrowsAsync<PortfolioConflictException>(() => Apply(row with { Transaction = external },
            second with { Decision = "distinct", Transaction = external }));
        Assert.Empty(repo.Transactions);
        var receipt = await Apply(row with { Transaction = external }, second with { Decision = "ignore", Transaction = external });
        Assert.Equal("CI", receipt.Outcomes);
        Assert.Single(repo.Transactions);
        Assert.Equal(18, repo.Revision);
    }
}
