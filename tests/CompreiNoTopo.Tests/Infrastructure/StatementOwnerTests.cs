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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using Microsoft.AspNetCore.TestHost;
using static CompreiNoTopo.Tests.Infrastructure.PortfolioOperationTests;

namespace CompreiNoTopo.Tests.Infrastructure;

// In the Identity group, with an emulator of its own. In the Operations group the tests that race two
// writes on one book answered 500 (emulator lock timeout) in about 6% of the runs with this test there,
// in whatever class and size, and in none of 31 runs without it. The cause was a read aborted inside the
// write transaction, which the SDK does not rerun (see ContendedTransactions); the test stays here.
public class StatementOwnerTests
{
    // Two investors on the real adapter: one cannot see, undo or disturb the other's migration.
    [Trait("Category", "Integration"), Trait("Suite", "Identity")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task AMigrationCanOnlyBeUndoneByItsOwner()
    {
        Assert.Equal("127.0.0.1:18582", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        const string owner = "user@test.com", other = "admin@test.com", old = "PREV-IFM-B3";
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-stmt-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestorePortfolioRepository(db);
        var legacy = new List<AddTransactionRequest>();
        // The statement holds May to November of 2026, 1000 a month.
        for (var month = new DateOnly(2026, 5, 1); month <= new DateOnly(2026, 11, 1); month = month.AddMonths(1))
            legacy.Add(new($"{month:yyyy-MM}-15", "Negociação", "Compra", old, "Previdência / Outros", 1, 1000, 1000, ExternalId: $"inv10:{month:yyyy-MM}"));
        Assert.True((await new ImportPortfolioUseCase(repo, repo, repo).ExecuteAsync(owner, new(legacy), default)).Ok);
        var before = (await repo.ReadCompleteAsync(owner, default)).RequireCurrent();

        using var root = PortfolioOperationTests.Host(repo);
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IStatementReader>(new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks())))));
        using var mine = Bearer(host, owner);
        using var theirs = Bearer(host, other);
        using var readOnly = Bearer(host, owner, "portfolio:read");
        var revision = before.Coverage!.Revision;

        using var migrated = await Statement(mine, Import + "?mode=migrate", "op-M", revision);
        var body = await migrated.Content.ReadAsStringAsync();
        Assert.True(migrated.StatusCode == HttpStatusCode.OK, migrated.StatusCode + " " + body);
        Assert.Equal(7, JsonSerializer.Deserialize<JsonElement>(body).GetProperty("removed").GetInt32());
        var after = (await repo.ReadCompleteAsync(owner, default)).RequireCurrent();

        // The other investor has an empty book: the same file is all new there, and the copy is not theirs.
        using var foreign = await Statement(theirs, Preview + "?mode=migrate");
        Assert.False((await foreign.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("swap", out var swap) &&
            swap.ValueKind != JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.NotFound, await Status(theirs, Revert("op-M"), "undo", 0));
        Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync("/api/v1/portfolio/operations/op-M")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(readOnly, Revert("op-M"), "undo", after.Coverage!.Revision));
        Assert.Equal(HttpStatusCode.OK, await Status(theirs, Import, "op-M", 0));
        var apart = await repo.ReadCompleteAsync(other, default);
        Assert.NotEmpty(apart.Transactions);
        Assert.All(apart.Transactions, t => Assert.Equal(other, t.OwnerId));
        Assert.Null(await repo.ReadArchiveAsync(other, "op-M", default));

        var untouched = (await repo.ReadCompleteAsync(owner, default)).RequireCurrent();
        Assert.Equal(after.Coverage.Revision, untouched.Coverage!.Revision);
        Assert.Equal(after.Transactions.OrderBy(t => t.Id), untouched.Transactions.OrderBy(t => t.Id));

        using var undone = await Statement(mine, Revert("op-M"), "undo", after.Coverage.Revision);
        body = await undone.Content.ReadAsStringAsync();
        Assert.True(undone.StatusCode == HttpStatusCode.OK, undone.StatusCode + " " + body);
        Assert.DoesNotContain("signature", body);
        Assert.Equal(before.Transactions.OrderBy(t => t.Id),
            (await repo.ReadCompleteAsync(owner, default)).RequireCurrent().Transactions.OrderBy(t => t.Id));
        Assert.Equal(apart.Transactions.Count, (await repo.ReadCompleteAsync(other, default)).Transactions.Count);
    }
}
