using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Fact]
    public async Task ConfirmedOperationSurvivesProjectionFailure()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        var receipt = await Receipt(await Send(client, "integration23", 17));
        repo.CoverageOverride = new(18, 17, 1, 1, 0, true, "pending");
        var pending = await repo.ReadCompleteAsync("fixture", default);
        Assert.Throws<PortfolioConflictException>(() => LedgerQuery.Build(pending, "fixture", new(2025, 2, 1), new()));
        using var paused = host.WithWebHostBuilder(b => b.UseSetting("Portfolio:PauseTransactions", "true"));
        using var previous = Client(paused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(previous, "new23", 18)).StatusCode);
        Assert.Equal(receipt.GetRawText(), (await Receipt(await previous.GetAsync(Base + "operations/integration23"))).GetRawText());
        repo.CoverageOverride = null;
        Assert.Equal(receipt.GetRawText(), (await Receipt(await Send(client, "integration23", 17))).GetRawText());
        Assert.Single(repo.Transactions);
        Assert.Equal(18, repo.Revision);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Recovery")]
    [IntegrationFact("ACCEPTANCE_23", null)]
    public async Task SyntheticSnapshotToFlutter()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        using var host = Host(repo);
        using var client = Client(host);
        await Receipt(await Send(client, "jan23", 17, Buy with { Notes = "" }));
        await Receipt(await Send(client, "feb23", 18, Buy with { Date = "2025-02-03", Notes = "" }));
        var text = await client.GetStringAsync(Base);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var snapshot = JsonSerializer.Deserialize<PortfolioSnapshot>(text, options)!;
        Assert.Equal(2, snapshot.Transactions.Count);
        Assert.Equal(2d, Assert.Single(snapshot.Assets).Quantity);
        Assert.Equal(20d, snapshot.ConsolidatedSummary!.TotalInvestedBrl);
        var ledger = LedgerQuery.Build(snapshot, snapshot.OwnerId, new(2025, 2, 28), new());
        Assert.Equal(20m, ledger.KnownAmountBrl);
        Assert.Equal(2, ledger.KnownCount);
        if (Environment.GetEnvironmentVariable("ACCEPTANCE_23") is { } output)
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { snapshot, ledger }, options));
    }
}
