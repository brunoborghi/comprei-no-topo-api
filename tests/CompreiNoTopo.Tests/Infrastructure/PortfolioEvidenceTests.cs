using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Tests.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Fact]
    public async Task MissingEvidenceDoesNotRepeatOrInvalidateThePortfolioRead()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        using var anonymous = host.CreateClient();
        const string include = Base + "?includeIncomeEvidence=true";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(include)).StatusCode);
        Assert.Equal(0, repo.SnapshotCalls);
        using var response = await client.GetAsync(include);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore && response.Headers.CacheControl.Private);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("incomeEvidenceUnavailable").GetBoolean());
        Assert.False(result.TryGetProperty("incomeEvidence", out _));
        Assert.Equal(1, repo.SnapshotCalls);
        var legacy = await client.GetFromJsonAsync<JsonElement>(Base);
        foreach (var field in new[] { "incomeEvidence", "incomeEvidenceUnavailable" })
            Assert.False(legacy.TryGetProperty(field, out _));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Base + "income-evidence")).StatusCode);
        Assert.Equal(2, repo.SnapshotCalls);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(include + "&returnsRevision=absent")).StatusCode);
    }

    [Fact]
    public async Task InlineEvidenceMatchesTheSeparateRouteWithoutAnotherBookRead()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Transactions.Add(new("t1", "user@test.com", "2025-01-02", "Negociação", "Compra",
            "TEST", "Stocks EUA", 2, 10, 100, 0, "Confirmado", "", Currency: "USD"));
        // Pin the persisted report, including its technical timestamp, across both reads.
        var basis = await repo.ReadCompleteAsync("user@test.com", default);
        var summary = CompreiNoTopo.Domain.Services.PortfolioConsolidationEngine
            .BuildConsolidatedSummary(TestConsolidation.Time, basis.Transactions, basis.Assets, new(2026, 12, 26));
        await repo.CommitAsync(basis, [], null, [], summary, default);
        var before = repo.SnapshotCalls;
        DateOnly pay = new(2025, 2, 10);
        var archive = new InstrumentRelease("fixture", pay, [], [], [], [],
            [new("TEST", new(2025, 1, 20), pay, 1.25m, ["official"])]);
        var projections = 0;
        var projection = new ProjectIncomeEvidence(() => archive, _ =>
        {
            projections++;
            return Task.FromResult<IReadOnlyDictionary<DateOnly, double>>(
                new Dictionary<DateOnly, double> { [pay] = 5.0 });
        }, TimeProvider.System);
        using var host = Host(services =>
        {
            services.AddSingleton<IPortfolioReader>(repo);
            services.AddSingleton(projection);
        });
        using var client = Client(host);
        var old = await client.GetFromJsonAsync<JsonElement>(Base + "?includeIncomeEvidence=false");
        Assert.False(old.TryGetProperty("incomeEvidence", out _));
        Assert.Equal(0, projections);
        var combined = await client.GetFromJsonAsync<JsonElement>(Base + "?includeIncomeEvidence=true");
        Assert.Equal(2, repo.SnapshotCalls - before);
        Assert.Equal(1, projections);
        Assert.False(combined.TryGetProperty("incomeEvidenceUnavailable", out _));
        var evidence = combined.GetProperty("incomeEvidence");
        Assert.True(evidence.GetProperty("managementOnly").GetBoolean());
        Assert.Equal(combined.GetProperty("coverage").GetProperty("revision").GetInt64(),
            evidence.GetProperty("revision").GetInt64());
        Assert.Equal(2.5m, evidence.GetProperty("evidence")[0].GetProperty("estimatedGross").GetDecimal());
        var separate = await client.GetFromJsonAsync<JsonElement>(Base + "income-evidence");
        Assert.True(JsonElement.DeepEquals(separate, evidence));
        Assert.Equal(3, repo.SnapshotCalls - before);
        foreach (var field in old.EnumerateObject().Where(p => p.Name != "exportedAt"))
            Assert.True(JsonElement.DeepEquals(field.Value, combined.GetProperty(field.Name)), field.Name);
    }

    [Fact]
    public async Task OptionalSourceFailureIsNotACancelledPortfolio()
    {
        var archive = new InstrumentRelease("fixture", new(2025, 2, 10), [], [], [], [], []);
        var projection = new ProjectIncomeEvidence(() => archive, _ => throw new HttpRequestException(),
            TimeProvider.System);
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var book = await repo.ReadCompleteAsync("test", default);
        Assert.Null(await projection.OptionalAsync(book, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => projection.OptionalAsync(book, new CancellationToken(true)));
    }
}
