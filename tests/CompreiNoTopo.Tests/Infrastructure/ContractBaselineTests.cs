using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class ContractBaselineTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> factory;
    public ContractBaselineTests(WebApplicationFactory<Program> factory) => this.factory = factory;

    [Fact]
    public async Task RuntimeRoutesPoliciesAndPublishedShapesMatchReviewedContract()
    {
        using var http = factory.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,
            (await http.GetAsync("/api/v1/portfolio/fundamentals")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,
            (await http.PostAsync("/api/v1/admin/market/sync-fundamentals", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,
            (await http.PostAsync("/api/v1/admin/market/sync-investor-flow", null)).StatusCode);
        var spec = JsonNode.Parse(await http.GetStringAsync("/openapi/v1.json"))!.AsObject();
        var routes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var route in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var path = route.RoutePattern.RawText!.TrimEnd('/');
            if (!path.StartsWith("/api/") && !path.StartsWith("/.well-known/")) continue;
            var policies = route.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy ?? "authenticated");
            var policy = string.Join("+", policies);
            foreach (var method in route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
                routes.Add(method + " " + path, policy.Length == 0 ? "no-policy" : policy);
        }
        Assert.Equal("AllowlistedInvestor", routes["GET /api/v1/market/calendar"]);
        Assert.Equal(routes["GET /api/v1/market/calendar"], routes["GET /api/market/calendar"]);
        foreach (var path in new[] { "/api/v1/market/calendar", "/api/market/calendar" })
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await http.GetAsync(path)).StatusCode);
        Assert.Equal("AllowlistedInvestor", routes["POST /api/v1/portfolio/reconcile"]);
        Assert.Equal("AllowlistedInvestor", routes["PUT /api/v1/portfolio/assets/{ticker}/valuation"]);
        Assert.Equal("AdminInvestor", routes["PUT /api/v1/admin/market/catalog/{ticker}"]);
        Assert.Equal("AllowlistedInvestor", routes["GET /api/v1/portfolio/income-evidence"]);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/portfolio/income-evidence")).StatusCode);
        foreach (var path in new[] { "/api/v1/market/fundamentals/TEST3", "/api/market/fundamentals/TEST3", "/api/v1/portfolio/benchmarks" })
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await http.GetAsync(path)).StatusCode);
        foreach (var key in new[] { "GET /api/market/fundamentals/{ticker}", "GET /api/v1/market/fundamentals/{ticker}",
            "GET /api/v1/portfolio/fundamentals", "GET /api/v1/portfolio/benchmarks" })
            Assert.Equal("AllowlistedInvestor", routes[key]);
        foreach (var suffix in new[] { "dumps/ingest", "snapshots/refresh", "dividends/{ticker}/preview", "dividends/{ticker}/confirm" })
        {
            var path = "/api/v1/admin/market/" + suffix;
            var operation = spec["paths"]![path]!["post"]!;
            Assert.Equal("AdminInvestor", routes["POST " + path]);
            Assert.Null(operation["requestBody"]);
            Assert.Equal("410", Assert.Single(operation["responses"]!.AsObject()).Key);
            if (suffix.Contains("{ticker}", StringComparison.Ordinal))
                Assert.Equal("ticker", operation["parameters"]![0]!["name"]!.GetValue<string>());
        }
        Assert.Equal("AdminInvestor", routes["POST /api/market/dumps/ingest"]);
        var schemas = spec["components"]!["schemas"]!;
        Assert.NotNull(schemas["RiskMetric"]!["properties"]!["estimate"]);
        Assert.Null(schemas["TickerFundamentalsResponse"]!["discriminator"]);
        Assert.Null(schemas["PortfolioCoverage"]!["properties"]!["readToken"]);
        Assert.Null(schemas["PortfolioConsolidatedSummary"]!["properties"]!["priorReturns"]);
        // Host and OAuth authorities vary by deployment. Retain paths and schema semantics.
        var snapshot = new JsonObject
        {
            ["routes"] = JsonSerializer.SerializeToNode(routes),
            ["paths"] = spec["paths"]!.DeepClone(),
            ["schemas"] = spec["components"]!["schemas"]!.DeepClone()
        };
        var output = Environment.GetEnvironmentVariable("CONTRACT_CAPTURE");
        if (!string.IsNullOrEmpty(output))
            await File.WriteAllTextAsync(output, snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        var expected = Path.Combine(AppContext.BaseDirectory, "contracts.runtime.json");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(await File.ReadAllTextAsync(expected)), snapshot),
            "Revisar o delta de rotas, políticas e schema com CONTRACT_CAPTURE antes de atualizar o contrato.");
    }
}
