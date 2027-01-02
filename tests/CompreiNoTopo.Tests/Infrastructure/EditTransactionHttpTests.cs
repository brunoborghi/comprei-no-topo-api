using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Correcting or removing one row of the ledger over HTTP: who may, against which revision, and what a refusal leaves.
public partial class PortfolioOperationTests
{
    private const string Owner = "user@test.com";

    private static Dictionary<string, object?> Change(string date = "2026-02-10", string type = "Compra", double? quantity = 10,
        double? unitPrice = 10, double totalBrl = 100, double feesBrl = 0, string notes = "") => new()
        {
            ["date"] = date,
            ["type"] = type,
            ["quantity"] = quantity,
            ["unitPrice"] = unitPrice,
            ["totalBrl"] = totalBrl,
            ["feesBrl"] = feesBrl,
            ["notes"] = notes
        };

    private static async Task<HttpResponseMessage> Edit(HttpClient client, string id, object body, string? key = "edit", long? revision = 17)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Base + "transactions/" + id) { Content = JsonContent.Create(body) };
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        if (revision != null) request.Headers.Add("X-Expected-Revision", revision.ToString());
        return await client.SendAsync(request);
    }

    private static async Task<(HttpStatusCode, string?, string?)> Refusal(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.GetProperty("code").GetString(),
            body.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
    }

    private static PortfolioUseCasesTests.FakePortfolioRepository ManualBook()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Transactions.AddRange([
            new("buy", Owner, "2026-01-10", "Negociação", "Compra", "ABCD3", "Ações BR", 10, 10, 100, 0, "Confirmado", ""),
            new("sale", Owner, "2026-03-10", "Negociação", "Venda", "ABCD3", "Ações BR", 4, 12, 48, 0, "Confirmado", ""),
            new("file", Owner, "2026-01-10", "Negociação", "Compra", "WXYZ3", "Ações BR", 5, 20, 100, 0, "Confirmado", "",
                ExternalId: "inv10:1")]);
        return repo;
    }

    [Fact]
    public async Task EditingRequiresTheRightCallerAndScope()
    {
        var repo = ManualBook();
        using var host = Host(repo);
        using var anonymous = host.CreateClient();
        using var expired = Bearer(host, Owner, minutes: -1);
        using var stranger = Bearer(host, "stranger@test.com");
        using var market = Bearer(host, Owner, "market:read");
        using var reader = Bearer(host, Owner, "portfolio:read");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Edit(anonymous, "buy", Change())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Edit(expired, "buy", Change())).StatusCode);
        foreach (var client in new[] { stranger, market, reader })
            Assert.Equal(HttpStatusCode.Forbidden, (await Edit(client, "buy", Change())).StatusCode);
        Assert.Equal(0, repo.SnapshotCalls);
        Assert.Equal(17, repo.Revision);
        using var writer = Bearer(host, Owner, "portfolio:write");
        Assert.Equal(HttpStatusCode.OK, (await Edit(writer, "buy", Change())).StatusCode);
    }

    // One row at a time follows the token, like adding and removing. See docs/arquitetura/seguranca.md.
    [Fact]
    public async Task EditingFollowsTheTokenLikeTheOtherSingleRowCommands()
    {
        var repo = ManualBook();
        using var host = StatementHost(repo, new Revoked());
        using var client = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Edit(client, "buy", Change())).StatusCode);
    }

    private sealed class Revoked : IAccountStatus
    {
        public Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task EditingAsksForTheKeyAndTheRevisionAndRepeatsWithoutASecondEffect()
    {
        var repo = ManualBook();
        using var host = Host(repo);
        using var client = Client(host);
        Assert.Equal((HttpStatusCode)428, (await Edit(client, "buy", Change(), null, null)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await Edit(client, "buy", Change(), "edit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Edit(client, "buy", Change(), "invalid.key")).StatusCode);
        Assert.Equal((HttpStatusCode.Conflict, "portfolio_conflict", null), await Refusal(await Edit(client, "buy", Change(), "late", 16)));
        Assert.Equal(HttpStatusCode.NotFound, (await Edit(client, "absent", Change(), "absent")).StatusCode);
        Assert.Equal(17, repo.Revision);

        using var response = await Edit(client, "buy", Change());
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("buy", body.GetProperty("transaction").GetProperty("id").GetString());
        Assert.Equal("2026-02-10", body.GetProperty("transaction").GetProperty("date").GetString());
        var receipt = body.GetProperty("receipt");
        Assert.Equal(("edit", "buy", 18L), (receipt.GetProperty("action").GetString(),
            receipt.GetProperty("transactionId").GetString(), receipt.GetProperty("revision").GetInt64()));

        Assert.Equal(receipt.GetRawText(), (await Receipt(await Edit(client, "buy", Change()))).GetRawText());
        Assert.Equal(receipt.GetRawText(), (await Receipt(await client.GetAsync(Base + "operations/edit"))).GetRawText());
        // The key belongs to that row, that content and that action.
        Assert.Equal(HttpStatusCode.Conflict, (await Edit(client, "buy", Change(notes: "outra"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Edit(client, "sale", Change())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, "edit", 17, delete: "buy")).StatusCode);
        Assert.Equal(18, repo.Revision);
        Assert.Equal(3, repo.Transactions.Count);
    }

    [Fact]
    public async Task AFieldThatIsMissingOrCannotChangeIsRefusedInsteadOfIgnored()
    {
        var repo = ManualBook();
        using var host = Host(repo);
        using var client = Client(host);
        foreach (var field in Change().Keys)
        {
            var body = Change();
            body.Remove(field);
            Assert.Equal(HttpStatusCode.BadRequest, (await Edit(client, "buy", body)).StatusCode);
        }
        foreach (var field in new[] { "ticker", "assetClass", "currency", "externalId", "status" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Edit(client, "buy", new Dictionary<string, object?>(Change()) { [field] = "X" })).StatusCode);
        foreach (var body in new[] { Change("2026-02-30"), Change("10/02/2026"), Change(type: "Permuta"), Change(type: "compra"),
            Change(quantity: -1), Change(quantity: null), Change(quantity: 0), Change(unitPrice: -1), Change(totalBrl: 0), Change(feesBrl: -1) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Edit(client, "buy", body)).StatusCode);
        Assert.Equal(17, repo.Revision);
    }

    [Fact]
    public async Task ALockedRowAnswersWithItsReasonOnBothCommands()
    {
        var repo = ManualBook();
        using var host = Host(repo);
        using var client = Client(host);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "transaction_locked", "imported"), await Refusal(await Edit(client, "file", Change())));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "transaction_locked", "imported"),
            await Refusal(await Send(client, "remove", 17, delete: "file")));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "position_oversold", null),
            await Refusal(await Edit(client, "buy", Change("2026-03-11"))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "position_oversold", null),
            await Refusal(await Send(client, "remove", 17, delete: "buy")));
        Assert.Equal(17, repo.Revision);
        // A refusal leaves no receipt, so the same key can carry the corrected intent.
        Assert.Equal(HttpStatusCode.OK, (await Edit(client, "buy", Change())).StatusCode);
    }

    [Fact]
    public async Task PausedCommandsRefuseTheEdit()
    {
        var repo = ManualBook();
        using var original = Host(repo);
        using var paused = original.WithWebHostBuilder(builder => builder.UseSetting("Portfolio:PauseTransactions", "true"));
        using var client = Client(paused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Edit(client, "buy", Change())).StatusCode);
        Assert.Equal(17, repo.Revision);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task EditIsOneRevisionOnOneDocumentPerRow() => EditOnTheRealAdapter(false);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public Task EditIsOneRevisionOnDailyBlocks() => EditOnTheRealAdapter(true);

    private static async Task EditOnTheRealAdapter(bool blocks)
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-edit-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var layout = blocks ? new DailyBlocks() : null;
        var repo = new FirestorePortfolioRepository(db, blocks: layout, reuseCommandReads: true);
        var user = db.Collection("users").Document(Owner);
        const string first = "2026-05-29", second = "2026-06-10";
        // 40 rows of one asset on two days. An unknown field of an older client must survive the edit.
        object Row(int n) => new
        {
            ownerId = Owner,
            date = n < 20 ? first : second,
            type = "Compra",
            ticker = "TEST3",
            assetClass = "Ações BR",
            quantity = 1,
            unitPrice = 10,
            totalBrl = 10,
            origin = "legacy"
        };
        if (layout != null) await layout.SeedAsync(user, 40, n => n < 20 ? first : second, ct, Row);
        else
        {
            var batch = db.StartBatch();
            for (var n = 0; n < 40; n++) batch.Create(user.Collection("transactions").Document($"t{n:D6}"), Row(n));
            await batch.CommitAsync(ct);
        }
        await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(Owner, ct);
        using var host = Host(repo);
        using var client = Client(host);
        using var other = Client(host, "admin@test.com");
        var added = await Receipt(await Send(client, "add", 1, Buy with { Date = "2026-03-16", Ticker = "ABCD3", Quantity = 10, TotalBrl = 100 }));
        var id = added.GetProperty("transactionId").GetString()!;
        var before = (await repo.ReadCompleteAsync(Owner, ct)).RequireCurrent();

        // Another account neither reaches the row nor learns that it exists.
        Assert.Equal(HttpStatusCode.NotFound, (await Edit(other, id, Change(first), "edit", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(other, "gone", 0, delete: id)).StatusCode);
        Assert.Empty((await repo.ReadCompleteAsync("admin@test.com", ct)).Transactions);

        var receipt = await Receipt(await Edit(client, id, Change(first), "edit", 2));
        Assert.Equal(3, receipt.GetProperty("revision").GetInt64());
        var after = await Same(before, id, first);
        Assert.Equal(before.Transactions.Single(t => t.Id == id).CreatedAt, after.Transactions.Single(t => t.Id == id).CreatedAt);
        Assert.NotEqual(before.Transactions.Single(t => t.Id == id).UpdatedAt, after.Transactions.Single(t => t.Id == id).UpdatedAt);
        Assert.Equal(Untouched(before), Untouched(after));
        Assert.Equal(receipt.GetRawText(), (await Receipt(await Edit(client, id, Change(first), "edit", 2))).GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(Base + "operations/edit")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Edit(client, id, Change(second), "edit", 2)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Edit(client, id, Change(second), "late", 2)).StatusCode);

        // The last row names its block. It moves to a day of its own, then into the middle of another one.
        await Receipt(await Edit(client, "t000039", Change("2026-07-01", quantity: 1, totalBrl: 10), "alone", 3));
        after = await Same(after, "t000039", "2026-07-01");
        await Receipt(await Edit(client, "t000039", Change(first, quantity: 1, totalBrl: 10), "joined", 4));
        after = await Same(after, "t000039", first);
        await Receipt(await Edit(client, "t000005", Change(first, quantity: 3, unitPrice: 9, totalBrl: 27, notes: "corrigido"), "value", 5));
        after = await Same(after, "t000005", first);
        Assert.Equal(42, after.Assets.Single(a => a.Ticker == "TEST3").Quantity);
        var stored = (await user.Collection("transactions").GetSnapshotAsync(ct)).Documents
            .Select(d => blocks ? d.GetValue<Dictionary<string, object>>("rows").GetValueOrDefault("t000005") as Dictionary<string, object>
                : d.Id == "t000005" ? d.ToDictionary() : null).Single(d => d != null)!;
        Assert.Equal("legacy", stored["origin"]);

        // The statement and a new correction see the row where it is now.
        var ledger = await client.GetFromJsonAsync<JsonElement>(Base + "ledger?size=100", ct);
        Assert.Equal(first, ledger.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "t000039")
            .GetProperty("date").GetString());
        var race = await Task.WhenAll(Edit(client, id, Change(second), "race-A", 6), Edit(client, id, Change("2026-06-11"), "race-B", 6));
        Assert.Single(race, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(race, r => r.StatusCode == HttpStatusCode.Conflict);
        await Receipt(await Send(client, "remove", 7, delete: id));
        var final = (await repo.ReadCompleteAsync(Owner, ct)).RequireCurrent();
        Assert.Equal((8L, 40), (final.Coverage!.Revision, final.Transactions.Count));
        Assert.DoesNotContain(final.Assets, a => a.Ticker == "ABCD3");

        static string Untouched(PortfolioSnapshot book) =>
            JsonSerializer.Serialize(book.Assets.Single(a => a.Ticker == "TEST3") with { UpdatedAt = null });

        // Same rows but the edited one, the same count, and no stale copy in the cache.
        async Task<PortfolioSnapshot> Same(PortfolioSnapshot basis, string edited, string date)
        {
            var opened = (await repo.ReadOpeningAsync(Owner, ct)).RequireCurrent();
            var full = (await repo.ReadCompleteAsync(Owner, ct)).RequireCurrent();
            Assert.Equal(full.Transactions, opened.Transactions);
            Assert.Equal(basis.Coverage!.Revision + 1, full.Coverage!.Revision);
            Assert.Equal(basis.Transactions.Where(t => t.Id != edited), full.Transactions.Where(t => t.Id != edited));
            Assert.Equal(basis.Transactions.Count, full.Transactions.Count);
            Assert.Equal(date, full.Transactions.Single(t => t.Id == edited).Date);
            return full;
        }
    }
}

