using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    private static readonly CreateCustomProduct Product = new(
        "custom-AB1", "AB1", "Contrato AB1", "Renda Fixa", "Banco teste", "pct_cdi", 101, "IR", "");

    private static async Task<HttpResponseMessage> CreateProduct(HttpClient client, string key,
        long revision, CreateCustomProduct? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Base + "custom-products");
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Expected-Revision", revision.ToString());
        request.Content = JsonContent.Create(body ?? Product);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task CutoverBlocksFinancialAccessBeforeExecutingHandlers()
    {
        using var host = Host(new CompreiNoTopo.Tests.Application.PortfolioUseCasesTests.FakePortfolioRepository());
        using var blocked = host.WithWebHostBuilder(b => b.UseSetting("Portfolio:FreezeForMigration", "true"));
        using var client = Client(blocked);
        using var guest = blocked.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Base)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Base)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await CreateProduct(client, "new", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, "op", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/health")).StatusCode);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task NamedAlertsArePrivateAndOnlyEnrichInvestorResponses()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        FirestoreDb Open() => new FirestoreDbBuilder
        {
            ProjectId = "demo-alerts-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var db = Open();
        var named = Open();
        var repo = new FirestorePortfolioRepository(db);
        using var host = Host(repo);
        using var connected = host.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<IPortfolioAlerts>(new NamedPortfolioAlerts(named))));
        using var client = Client(connected);
        var before = await client.GetFromJsonAsync<JsonElement>(Base);
        var uid = before.GetProperty("ownerId").GetString()!;
        var doc = named.Document($"users/{uid}/priceAlerts/my-alert");
        await doc.SetAsync(new { ownerId = uid, ticker = "XYZ", targetValue = 30, active = true, ruleType = "above_price" });
        var read = await client.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal("XYZ", Assert.Single(read.GetProperty("priceAlerts").EnumerateArray()).GetProperty("ticker").GetString());
        var export = await client.GetFromJsonAsync<JsonElement>(Base + "export?format=json");
        Assert.Single(export.GetProperty("priceAlerts").EnumerateArray());
        Assert.Empty((await repo.ReadCompleteAsync(uid, default)).PriceAlerts);
        using var other = Client(connected, "admin@test.com");
        Assert.Empty((await other.GetFromJsonAsync<JsonElement>(Base)).GetProperty("priceAlerts").EnumerateArray());
        await doc.UpdateAsync("ownerId", "different-user");
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Base)).StatusCode);
    }

    [Fact]
    public void ProductContractRejectsAmbiguousIdsAndInvalidFields()
    {
        Assert.True(Product.IsValid());
        foreach (var invalid in new[] { Product with { Id = "a/b" }, Product with { Id = "__reserved__" },
            Product with { Code = " " }, Product with { RateValue = double.NaN },
            Product with { RateValue = 501 }, Product with { CurveType = "usd" },
            Product with { Notes = new string('x', 281) }, Product with { Institution = "" } })
            Assert.False(invalid.IsValid());
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ProductIsAtomicPrivateAndTradableOnAnotherDevice()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-products-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        using var app = Host(new FirestorePortfolioRepository(db));
        using var writer = Client(app);
        using var guest = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateProduct(guest, "prod", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await writer.PostAsJsonAsync(Base + "custom-products", Product)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateProduct(writer, "invalid", 0, Product with { Id = "a/b" })).StatusCode);
        var both = await Task.WhenAll(CreateProduct(writer, "prod", 0), CreateProduct(writer, "prod", 0));
        var receipts = await Task.WhenAll(both.Select(Receipt));
        Assert.Equal(receipts[0].GetRawText(), receipts[1].GetRawText());
        Assert.Equal(1, receipts[0].GetProperty("revision").GetInt64());

        using var other = Host(new FirestorePortfolioRepository(db));
        using var reader = Client(other);
        using var stranger = Client(other, "admin@test.com");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(Base + "operations/prod")).StatusCode);
        Assert.Empty((await stranger.GetFromJsonAsync<JsonElement>(Base)).GetProperty("customProducts").EnumerateArray());
        var replay = await Receipt(await reader.GetAsync(Base + "operations/prod"));
        Assert.Equal(receipts[0].GetRawText(), replay.GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, (await CreateProduct(reader, "prod", 0, Product with { Name = "Outro" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await CreateProduct(reader, "dup", 1, Product with { Id = "different" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(Base + "operations/dup")).StatusCode);
        var snap = await reader.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal(Product.Id, Assert.Single(snap.GetProperty("customProducts").EnumerateArray()).GetProperty("id").GetString());
        var order = Buy with { CustomProductId = Product.Id, Ticker = Product.Code, AssetClass = "Previdência / Outros" };
        Assert.Equal(HttpStatusCode.Created, (await Send(reader, "buy", 1, order)).StatusCode);
        var fresh = await writer.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal(Product.Id, Assert.Single(fresh.GetProperty("transactions").EnumerateArray()).GetProperty("customProductId").GetString());
        var second = Product with { Id = "second", Code = "AB2" };
        Assert.Equal(HttpStatusCode.Conflict, (await CreateProduct(writer, "late", 1, second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CreateProduct(writer, "next", 2, second)).StatusCode);
        var after = await reader.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal("current", after.GetProperty("coverage").GetProperty("status").GetString());
        Assert.Equal(3, after.GetProperty("coverage").GetProperty("projectionRevision").GetInt64());
        Assert.Equal(2, after.GetProperty("customProducts").GetArrayLength());
    }
}
