using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Fact]
    public async Task OverviewQueriesRequireAnInvestor()
    {
        using var host = Host(new Application.PortfolioUseCasesTests.FakePortfolioRepository());
        using var anonymous = host.CreateClient();
        foreach (var query in new[] { "summary", "positions?revision=1", "?useProjection=true" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Base + query)).StatusCode);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public async Task OverviewIsRevisionBoundAndPagesAreComplete()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-overview-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestorePortfolioRepository(db);
        const string uid = "user@test.com";
        var user = db.Collection("users").Document(uid);
        var batch = db.StartBatch();
        for (var i = 0; i < 5; i++)
            batch.Create(user.Collection("transactions").Document($"row-{i}"), new
            {
                ownerId = uid,
                date = "2025-01-02",
                type = "Compra",
                ticker = $"SYN{i}3",
                assetClass = "Ações BR",
                quantity = 1,
                unitPrice = 10,
                totalBrl = 10
            });
        await batch.CommitAsync();
        using var host = Host(repo);
        using var client = Client(host);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "summary")).StatusCode);
        var legacy = await client.GetFromJsonAsync<JsonElement>(Base + "?useProjection=true");
        Assert.Equal(5, legacy.GetProperty("transactions").GetArrayLength());
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
        using var result = await client.GetAsync(Base + "summary");
        result.EnsureSuccessStatusCode();
        Assert.True(result.Headers.CacheControl!.Private && result.Headers.CacheControl.NoStore);
        var summary = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, summary.GetProperty("revision").GetInt64());
        Assert.Equal(50, summary.GetProperty("totalInvestedBrl").GetDouble());
        Assert.Equal(5, summary.GetProperty("assetCount").GetInt32());
        Assert.False(summary.TryGetProperty("transactions", out _));
        Assert.False(summary.TryGetProperty("assets", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Base + "positions?revision=1&size=251")).StatusCode);
        var ids = new List<string>();
        string? after = null;
        do
        {
            var url = Base + "positions?revision=1&size=2" + (after == null ? "" : "&after=" + Uri.EscapeDataString(after));
            var page = await client.GetFromJsonAsync<JsonElement>(url);
            Assert.Equal(5, page.GetProperty("total").GetInt32());
            var rows = page.GetProperty("items");
            Assert.InRange(rows.GetArrayLength(), 1, 2);
            ids.AddRange(rows.EnumerateArray().Select(a => a.GetProperty("id").GetString()!));
            after = page.GetProperty("nextAfter").GetString();
            Assert.InRange(ids.Count, 1, 5);
        } while (after != null);
        var full = await client.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal(full.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("id").GetString()), ids);
        foreach (var run in Enumerable.Range(0, 2))
        {
            var projected = await client.GetFromJsonAsync<JsonElement>(Base + "?useProjection=true");
            foreach (var field in full.EnumerateObject().Where(p => p.Name != "exportedAt"))
                Assert.True(JsonElement.DeepEquals(field.Value, projected.GetProperty(field.Name)), field.Name);
        }
        using var second = Client(host, "admin@test.com");
        Assert.Equal(HttpStatusCode.Conflict, (await second.GetAsync(Base + "positions?revision=1")).StatusCode);
        // Another replica commits while the first one still holds the previous opening.
        var other = new FirestorePortfolioRepository(db);
        await new DeleteTransactionUseCase(other, other, other).ExecuteAsync(uid, "row-1", default);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "positions?revision=1&after=" + ids[1])).StatusCode);
        var changed = await client.GetFromJsonAsync<JsonElement>(Base + "?useProjection=true");
        Assert.Equal(4, changed.GetProperty("transactions").GetArrayLength());
        // A definitive read observing an out-of-band edit must suspend even a warm entry.
        await user.Collection("transactions").Document("row-0").UpdateAsync("notes", "same row count");
        var inconsistent = await repo.ReadCompleteAsync(uid, default);
        Assert.Equal("pending", inconsistent.Coverage!.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "?useProjection=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "summary")).StatusCode);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
        var repaired = await client.GetFromJsonAsync<JsonElement>(Base + "summary");
        Assert.Equal(3, repaired.GetProperty("revision").GetInt64());
        // A foreign owner aborts the read before mapping. The cached copy must also be rejected.
        var row = user.Collection("transactions").Document("row-0");
        await client.GetFromJsonAsync<JsonElement>(Base + "?useProjection=true");
        await row.UpdateAsync("ownerId", "different");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, default));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "?useProjection=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "summary")).StatusCode);
        await row.UpdateAsync("ownerId", uid);
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
        var state = user.Collection("consolidated").Document("revision");
        await state.UpdateAsync("transfer", "test");
        foreach (var query in new[] { "summary", "positions?revision=4", "?useProjection=true" })
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + query)).StatusCode);
        await state.UpdateAsync("transfer", FieldValue.Delete);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "summary")).StatusCode);
        await state.UpdateAsync("ownerId", "different");
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base + "?useProjection=true")).StatusCode);
    }
}
