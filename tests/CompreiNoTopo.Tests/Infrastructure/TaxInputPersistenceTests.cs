using System.Net;
using System.Net.Http.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    [Trait("Category", "Integration"), Trait("Suite", "Fiscal")]
    [IntegrationFact("TEST_TAX_INPUTS")]
    public async Task LocalTaxInputsAreIsolatedConditionalAndSurviveRestart()
    {
        Assert.Equal("127.0.0.1:18581", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-tax-" + Guid.NewGuid().ToString("N")[..12],
            DatabaseId = "acceptance-p0",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        const string route = Base + "tax-report";
        using var host = Host(new FirestorePortfolioRepository(db));
        using var client = Client(host);
        Assert.Equal(HttpStatusCode.Created, (await Send(client, "tax-op", 0)).StatusCode);
        var inputs = TaxInputs.Empty with { Openings = [new(2025, "fii", 18.45m)] };
        var edit = new TaxUpdate(2025, 1, inputs);
        var writes = await Task.WhenAll(client.PutAsJsonAsync(route + "/inputs", edit),
            client.PutAsJsonAsync(route + "/inputs", edit));
        Assert.Single(writes, response => response.StatusCode == HttpStatusCode.Conflict);
        var response = Assert.Single(writes, response => response.StatusCode == HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl!.NoStore);
        using var reloaded = Host(new FirestorePortfolioRepository(db));
        using var next = Client(reloaded);
        var report = await next.GetFromJsonAsync<TaxReport>(route + "?year=2025");
        Assert.Equal(1, report!.Revision);
        Assert.Equal(1, report.Assessment!.Inputs.Version);
        Assert.Equal(18.45m, Assert.Single(report.Assessment.Inputs.Openings).Loss);
        using var other = Client(reloaded, "admin@test.com");
        Assert.Equal(HttpStatusCode.Created, (await Send(other, "tax-op", 0)).StatusCode);
        var foreign = await other.GetFromJsonAsync<TaxReport>(route + "?year=2025");
        Assert.Empty(foreign!.Assessment!.Inputs.Openings);
        Assert.Equal(HttpStatusCode.Created, (await Send(next, "tax-next", 1)).StatusCode);
        var stale = edit with { Inputs = report.Assessment.Inputs };
        Assert.Equal(HttpStatusCode.Conflict, (await next.PutAsJsonAsync(route + "/inputs", stale)).StatusCode);
    }
}
