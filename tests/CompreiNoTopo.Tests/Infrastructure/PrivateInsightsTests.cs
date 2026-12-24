using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Ai;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PrivateInsightsTests
{
    private sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Requests { get; } = [];
        public bool Reject { get; set; }
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var prompt = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add(prompt);
            if (Reject) return new(HttpStatusCode.Forbidden) { Content = new StringContent("PRIVATE_ERROR") };
            var marker = prompt.Contains("ACCOUNT_A") ? "ACCOUNT_A" :
                prompt.Contains("ACCOUNT_B") ? "ACCOUNT_B" : $"generation-{Requests.Count}";
            var text = JsonSerializer.Serialize(new { headline = marker, summary = marker,
                sheets = new[] { new { sheetName = "Planilha 1" } } });
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                candidates = new[] { new { content = new { parts = new[] { new { text } } } } }
            }) };
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private static MarketBriefingRequest Brief(string account, int share) => new(
        Json(new[] { "Notícia comum de abertura", "Outra notícia" }), null, null, null,
        ["AAA3", "BBB3", "CCC3", "DDD3", "EEE3", "FFF3"], Json(new { account, share }), false);

    [Fact]
    public async Task AuthenticatedAliasAndV1AreIsolatedAndNotCacheable()
    {
        using var provider = new Provider();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.ConfigureTestServices(services =>
                services.AddSingleton(new GeminiAiService(provider, () => "stub")));
        });
        using var client = factory.CreateClient();
        foreach (var (prefix, email, marker, share) in new[] {
            ("/api/ai", "user@test.com", "ACCOUNT_A", 90),
            ("/api/v1/ai", "admin@test.com", "ACCOUNT_B", 10)
        })
        {
            client.DefaultRequestHeaders.Authorization = null;
            var denied = await client.PostAsJsonAsync(prefix + "/market-briefing", Brief(marker, share));
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, false));
            var reply = await client.PostAsJsonAsync(prefix + "/market-briefing", Brief(marker, share));
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.True(reply.Headers.CacheControl?.NoStore);
            Assert.True(reply.Headers.CacheControl?.Private);
            var content = await reply.Content.ReadAsStringAsync();
            Assert.Contains(marker, content);
            Assert.DoesNotContain(share == 90 ? "ACCOUNT_B" : "ACCOUNT_A", content);
        }
        Assert.Equal(2, provider.Requests.Count);
    }

    [Fact]
    public async Task SharedServiceDoesNotReusePrivateAllocation()
    {
        using var provider = new Provider();
        var service = new GeminiAiService(provider, () => "stub");
        var first = Json(await service.GenerateMarketBriefingAsync(Brief("ACCOUNT_A", 90), default));
        var second = Json(await service.GenerateMarketBriefingAsync(Brief("ACCOUNT_B", 10), default));
        Assert.Contains("ACCOUNT_A", first.GetRawText());
        Assert.DoesNotContain("ACCOUNT_A", second.GetRawText());
        Assert.Contains("ACCOUNT_B", second.GetRawText());
        Assert.False(second.GetProperty("briefing").GetProperty("cached").GetBoolean());
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(0, Json(service.GetStatus()).GetProperty("cacheEntries").GetInt32());
    }

    [Fact]
    public async Task RoundedPriceDoesNotHideChangedStatementOrMissingCoverage()
    {
        using var provider = new Provider();
        var service = new GeminiAiService(provider, () => "stub");
        var asset = new AnalyzeAssetRequest("TEST3", "Teste", "Ações", null, 10.01, "BRL", null,
            null, null, Json(new[] { new { year = 2024 } }), false);
        var first = Json(await service.AnalyzeAssetAsync(asset, default));
        var second = Json(await service.AnalyzeAssetAsync(asset with { Price = 10.02, DreSummary = Json(new[] { new { year = 2025 } }) }, default));
        var missing = Json(await service.AnalyzeAssetAsync(asset with { DreSummary = null }, default));
        Assert.Contains("generation-1", first.GetRawText());
        Assert.Contains("generation-2", second.GetRawText());
        Assert.True(missing.GetProperty("insufficientData").GetBoolean());
        Assert.False(second.GetProperty("insufficientData").GetBoolean());
        Assert.Equal(3, provider.Requests.Count);
    }

    [Fact]
    public async Task OnlySchemaIsForwardedAndRepeatedImportIsFresh()
    {
        using var provider = new Provider();
        var service = new GeminiAiService(provider, () => "stub");
        var sheet = new ImportSheetSample("PRIVATE_SHEET", ["Data", "CPF 12345678900", "x@example.org"], 20,
            [new() { ["Data"] = Json("PRIVATE_VALUE") }]);
        var request = new AnalyzeImportRequest("PRIVATE_FILE", "csv", [sheet], false);
        for (int i = 0; i < 2; i++)
        {
            var result = Json(await service.AnalyzeImportAsync(request, default));
            Assert.Contains("PRIVATE_SHEET", result.GetRawText());
            Assert.True(result.GetProperty("coverage").GetProperty("schemaOnly").GetBoolean());
        }
        Assert.Equal(2, provider.Requests.Count);
        Assert.All(provider.Requests, prompt => {
            Assert.Contains("Data", prompt);
            Assert.DoesNotContain("PRIVATE_", prompt);
            Assert.DoesNotContain("12345678900", prompt);
            Assert.DoesNotContain("example.org", prompt);
        });
    }

    [Fact]
    public async Task MissingProviderAndUpstreamErrorsNeverReturnPreviousResponseOrBody()
    {
        using var provider = new Provider();
        bool enabled = true;
        var service = new GeminiAiService(provider, () => enabled ? "stub" : null);
        var request = Brief("ACCOUNT_A", 90);
        await service.GenerateMarketBriefingAsync(request, default);
        enabled = false;
        var offline = await Assert.ThrowsAsync<GeminiApiException>(() => service.GenerateMarketBriefingAsync(request, default));
        Assert.Equal(503, offline.StatusCode);
        Assert.Single(provider.Requests);
        enabled = true;
        provider.Reject = true;
        var error = await Assert.ThrowsAsync<GeminiApiException>(() => service.GenerateMarketBriefingAsync(request, default));
        Assert.DoesNotContain("PRIVATE_ERROR", error.Message);
        Assert.DoesNotContain("ACCOUNT_A", error.Message);
    }
}
