using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Fact]
    public async Task UndoRecoversTheOriginalReceiptAndRefusesAChangedTransactionOrRevision()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        var added = await Receipt(await Send(client, "order", 17));
        var id = added.GetProperty("transactionId").GetString()!;
        var deleted = await Receipt(await Send(client, "undo", 18, delete: id));
        Assert.Equal("delete", deleted.GetProperty("action").GetString());
        Assert.Equal(id, deleted.GetProperty("transactionId").GetString());
        Assert.Equal(deleted.GetRawText(), (await Receipt(await client.GetAsync(Base + "operations/undo"))).GetRawText());
        Assert.Equal(deleted.GetRawText(), (await Receipt(await Send(client, "undo", 18, delete: id))).GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "undo", 18, delete: "other")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "undo", 19, delete: id)).StatusCode);
        Assert.Equal(19, repo.Revision);
        Assert.Empty(repo.Transactions);
    }

    [Fact]
    public void FinancialPortsHaveNoImplicitFallbacks()
    {
        Type[] ports = [typeof(IPortfolioReader), typeof(IPortfolioCommitter), typeof(IPortfolioProjection),
            typeof(IOperationReceipts), typeof(IImportProgress), typeof(IPortfolioRecovery), typeof(IClassTargets),
            typeof(ITaxInputsStore), typeof(IPortfolioMaintenance), typeof(ILedgerReader), typeof(ITransactionPageReader), typeof(IMarketEvidenceReader),
            typeof(ILiveQuoteProvider), typeof(ITreasuryPriceProvider), typeof(ISharedMarketRepository)];
        foreach (var port in ports)
            Assert.All(port.GetMethods(), method => Assert.True(method.IsAbstract, $"{port.Name}.{method.Name}"));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TargetsCreateOnlyTheOwnersFinancialFieldsAndUseIndependentRevisions()
    {
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"),
            new[] { "127.0.0.1:18581", "127.0.0.1:18587" });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-target-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        using var host = Host(new FirestorePortfolioRepository(db));
        using var a = Client(host);
        using var b = Client(host, "admin@test.com");
        static async Task<HttpResponseMessage> Put(HttpClient client, string assetClass, int revision)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, Base + "targets")
            {
                Content = JsonContent.Create(new UpdateTargetsRequest(new() { [assetClass] = 100 }))
            };
            request.Headers.IfMatch.Add(new($"\"{revision}\""));
            return await client.SendAsync(request);
        }
        Assert.Equal((HttpStatusCode)428, (await a.PutAsJsonAsync(Base + "targets", new UpdateTargetsRequest(new()))).StatusCode);
        var first = await Put(a, "FIIs", 0);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("\"1\"", first.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(a, "Cripto", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(b, "Tesouro", 0)).StatusCode);
        var own = await a.GetFromJsonAsync<JsonElement>(Base);
        var other = await b.GetFromJsonAsync<JsonElement>(Base);
        Assert.Equal(100, own.GetProperty("classTargets").GetProperty("FIIs").GetDouble());
        Assert.Equal(100, other.GetProperty("classTargets").GetProperty("Tesouro").GetDouble());
        Assert.Equal(1, own.GetProperty("coverage").GetProperty("targetRevision").GetInt64());
        Assert.Equal(0, own.GetProperty("coverage").GetProperty("revision").GetInt64());
        var uid = own.GetProperty("ownerId").GetString()!;
        var profile = db.Collection("users").Document(uid);
        var doc = await profile.GetSnapshotAsync();
        Assert.Equal(uid, doc.GetValue<string>("ownerId"));
        Assert.Equal(new[] { "classTargets", "ownerId", "targetRevision", "updatedAt" }, doc.ToDictionary().Keys.Order());
        await profile.UpdateAsync("ownerId", other.GetProperty("ownerId").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Put(a, "Cripto", 1)).StatusCode);
    }

    [Fact]
    public async Task MissingProductPendingProjectionAndMismatchedIntentDoNotWrite()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var add = new AddTransactionUseCase(repo, repo, repo);
        var missing = Buy with { Ticker = "CDB", CustomProductId = "foreign" };
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            add.ExecuteAsync("user", missing, default, PortfolioAttempt.Create("a", "add", missing, 17)));
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            add.ExecuteAsync("user", Buy, default, PortfolioAttempt.Create("b", "delete", Buy, 17)));
        repo.CoverageOverride = new(17, null, 0, 0, 0, true, "pending");
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            add.ExecuteAsync("user", Buy, default, PortfolioAttempt.Create("c", "add", Buy, 17)));
        Assert.Equal(17, repo.Revision);
        Assert.Empty(repo.Transactions);
        foreach (var key in new[] { "a", "b", "c" })
            Assert.Null(await repo.FindOperationAsync("user", key, default));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task ValuationRaceAndLegacyChangesFenceEveryPublication()
    {
        Assert.Contains(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"),
            new[] { "127.0.0.1:18581", "127.0.0.1:18587" });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-auth-" + Guid.NewGuid().ToString("N")[..10],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var store = new FirestorePortfolioRepository(db);
        using var host = Host(store);
        using var client = Client(host);
        await Receipt(await Send(client, "add", 0, Buy with { Ticker = "PREV", AssetClass = "Outros" }));
        const string path = "assets/PREV/valuation?expected=0";
        var change = new UpdateAssetValuationRequest(123);
        var race = await Task.WhenAll(Command(client, path, "v", 1, change), Command(client, path, "v", 1, change));
        var receipts = await Task.WhenAll(race.Select(Receipt));
        Assert.Equal(receipts[0].GetRawText(), receipts[1].GetRawText());
        var uid = (await client.GetFromJsonAsync<JsonElement>(Base)).GetProperty("ownerId").GetString()!;
        var user = db.Collection("users").Document(uid);
        var basis = await store.ReadCompleteAsync(uid, default);
        Assert.Equal(2, basis.Coverage!.Revision);
        Assert.Single(Assert.Single(basis.Assets).Pricing!.History);
        var attempt = PortfolioAttempt.Create("late", "reconcile", "reconcile", 2).Confirm("reconcile", 3, 1);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => store.PublishProjectionAsync(basis,
            [basis.Assets[0] with { OwnerId = "other" }], basis.ConsolidatedSummary!, attempt, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => store.CommitAsync(basis, [], null,
            basis.Assets, basis.ConsolidatedSummary!, default, attempt with { Action = "delete" }));
        await user.Collection("consolidated").Document("returns").UpdateAsync("legacy", 1);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => store.PublishProjectionAsync(basis,
            basis.Assets, basis.ConsolidatedSummary!, attempt, default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => store.SaveTaxInputsAsync(uid,
            basis.Coverage, TaxInputs.Empty, default));
        Assert.Null(await store.FindOperationAsync(uid, "late", default));
        Assert.Equal(2, (await store.ReadCompleteAsync(uid, default)).Coverage!.Revision);
        await user.SetAsync(new { ownerId = uid });
        await user.Collection("consolidated").Document("revision").UpdateAsync("transfer", "blocked");
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            store.SaveClassTargetsAsync(uid, new() { ["FIIs"] = 100 }, 0, default));
    }

    private static async Task<HttpResponseMessage> Command(HttpClient client, string path, string key, long? revision,
        object? payload = null)
    {
        using var request = new HttpRequestMessage(path.StartsWith("assets/") ? HttpMethod.Put : HttpMethod.Post, Base + path);
        request.Headers.Add("Idempotency-Key", key);
        if (revision != null) request.Headers.Add("X-Expected-Revision", revision.ToString());
        if (payload != null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task ValuationAndRestoreAreBoundToOwnerBookAndPricingVersion()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        await Receipt(await Send(client, "add", 17, Buy with { Ticker = "PREV", AssetClass = "Outros" }));
        const string path = "assets/PREV/valuation?expected=0";
        var body = new UpdateAssetValuationRequest(125);
        var preview = await client.PutAsJsonAsync(Base + path + "&preview=true", body);
        Assert.False((await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetBoolean());
        Assert.Equal(18, repo.Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await Command(client, path, "stale", 17, body)).StatusCode);
        var saved = await Receipt(await Command(client, path, "value", 18, body));
        Assert.Equal("valuation", saved.GetProperty("action").GetString());
        Assert.Equal("PREV", saved.GetProperty("transactionId").GetString());
        Assert.Equal(19, saved.GetProperty("revision").GetInt64());
        Assert.Equal(saved.GetRawText(), (await Receipt(await Command(client, path, "value", 18, body))).GetRawText());
        Assert.Equal(saved.GetRawText(), (await Receipt(await client.GetAsync(Base + "operations/value"))).GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await Client(host, "admin@test.com").GetAsync(Base + "operations/value")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Command(client, path, "value", 18, new UpdateAssetValuationRequest(120))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Command(client, path + "&maturity=2030-01-01", "value", 18, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Command(client, path, "other", 19, body)).StatusCode);
        Assert.Equal(19, repo.Revision);
        const string restore = "assets/PREV/valuation?expected=1&restore=0";
        var undo = await Receipt(await Command(client, restore, "undo", 19, new UpdateAssetValuationRequest()));
        Assert.Equal(undo.GetRawText(), (await Receipt(await Command(client, restore, "undo", 19, new UpdateAssetValuationRequest()))).GetRawText());
        Assert.Equal(20, repo.Revision);
        Assert.Equal(2, Assert.Single(repo.Assets).Pricing!.History.Count);
    }

    [Fact]
    public async Task ReconciliationAndClassicImportPublishRecoverableReceipts()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        var import = new ImportPortfolioRequest([Buy]);
        var saved = await Receipt(await Command(client, "import", "file", 17, import));
        Assert.Equal(saved.GetRawText(), (await Receipt(await Command(client, "import", "file", 17, import))).GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, (await Command(client, "reconcile", "file", 17)).StatusCode);
        var rebuilt = await Receipt(await Command(client, "reconcile", "refresh", 18));
        Assert.Equal("reconcile", rebuilt.GetProperty("action").GetString());
        Assert.Equal(rebuilt.GetRawText(), (await Receipt(await Command(client, "reconcile", "refresh", 18))).GetRawText());
        Assert.Equal(19, repo.Revision);
        Assert.Single(repo.Transactions);
    }

    [Fact]
    public async Task VersionedCutoverRejectsMissingHeadersAndAllowsReceiptLookup()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var legacy = Host(repo);
        using var host = legacy.WithWebHostBuilder(b => b.UseSetting("Portfolio:RequireVersionedCommands", "true"));
        using var client = Client(host);
        Assert.Equal((HttpStatusCode)428, (await client.PostAsJsonAsync(Base + "transactions", Buy)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await Command(client, "transactions", "no-revision", null, Buy)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await client.DeleteAsync(Base + "transactions/missing")).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await client.PostAsync(Base + "reconcile", null)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await client.PostAsJsonAsync(Base + "import", new ImportPortfolioRequest([Buy]))).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await client.PutAsJsonAsync(Base + "assets/PREV/valuation", new UpdateAssetValuationRequest(20))).StatusCode);
        Assert.Equal(17, repo.Revision);
        var saved = await Receipt(await Send(client, "ok", 17));
        Assert.Equal(saved.GetRawText(), (await Receipt(await client.GetAsync(Base + "operations/ok"))).GetRawText());
    }
}
