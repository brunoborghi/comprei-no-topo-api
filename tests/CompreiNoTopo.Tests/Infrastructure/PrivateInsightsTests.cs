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
    internal sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Requests { get; } = [];
        public bool Reject { get; set; }
        public string? Response { get; init; }
        public Func<string, string>? Reply { get; init; }
        public static string Valid(string marker) => JsonSerializer.Serialize(new
        {
            headline = marker,
            summary = marker,
            sentiment = "Neutro",
            macroHighlights = new[] { "Selic" },
            portfolioImpact = "Estável",
            watchToday = new[] { "IPCA" },
            strengths = new[] { "Margem" },
            risks = new[] { "Dívida" },
            valuationRead = "Teste",
            dividendRead = "Teste",
            verdictLabel = "Teste",
            sheets = new[] { new { sheetName = "Planilha 1" } }
        });
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var prompt = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add(prompt);
            if (Reject) return new(HttpStatusCode.Forbidden) { Content = new StringContent("PRIVATE_ERROR") };
            var marker = prompt.Contains("ACCOUNT_A") ? "ACCOUNT_A" :
                prompt.Contains("ACCOUNT_B") ? "ACCOUNT_B" : $"generation-{Requests.Count}";
            var text = Reply?.Invoke(prompt) ?? Response ?? Valid(marker);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text } } } } }
                })
            };
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    internal static MarketBriefingRequest Brief(string account, int share) => new(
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

    [Theory]
    [InlineData("/api/ai/analyze-asset", "{}")]
    [InlineData("/api/v1/ai/analyze-asset", "[]")]
    [InlineData("/api/ai/market-briefing", "{}")]
    [InlineData("/api/v1/ai/market-briefing", "{\"model\":\"PRIVATE_CONTENT\"}")]
    public async Task EmptyProviderResultIsRejectedWithoutRetryOrExposure(string route, string payload)
    {
        using var provider = new Provider { Response = payload };
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
                services.AddSingleton(new GeminiAiService(provider, () => "stub")));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        using var response = route.EndsWith("analyze-asset", StringComparison.Ordinal)
            ? await client.PostAsJsonAsync(route, new { ticker = "TEST", name = "Teste", assetClass = "Stocks EUA" })
            : await client.PostAsJsonAsync(route, Brief("ACCOUNT_A", 90));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Single(provider.Requests);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE_CONTENT", body);
        Assert.DoesNotContain("ACCOUNT_A", body);
        using var json = JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("error").GetString()));
    }

    [Theory]
    [InlineData(true, "summary", "\"   \"")]
    [InlineData(true, "strengths", "[null]")]
    [InlineData(true, "risks", "{}")]
    [InlineData(true, "valuationRead", "null")]
    [InlineData(true, "verdictLabel", "123")]
    [InlineData(true, "dividendRead", "false")]
    [InlineData(false, "sentiment", "\"inventado\"")]
    [InlineData(false, "macroHighlights", "[1]")]
    [InlineData(false, "portfolioImpact", "null")]
    [InlineData(false, "watchToday", "[\" \"]")]
    [InlineData(false, "headline", "\"\"")]
    [InlineData(false, "summary", "null")]
    public async Task InvalidRequiredFieldIsNotSuccessful(bool asset, string key, string replacement)
    {
        var result = System.Text.Json.Nodes.JsonNode.Parse(Provider.Valid("synthetic"))!.AsObject();
        result[key] = System.Text.Json.Nodes.JsonNode.Parse(replacement);
        using var provider = new Provider { Response = result.ToJsonString() };
        var service = new GeminiAiService(provider, () => "stub");
        var error = await Assert.ThrowsAsync<GeminiApiException>(() => asset
            ? service.AnalyzeAssetAsync(new("TEST", "Teste", "Stocks EUA", null, 10, "USD", null, null, null, null, false), default)
            : service.GenerateMarketBriefingAsync(Brief("ACCOUNT_A", 90), default));
        Assert.Equal(502, error.StatusCode);
        Assert.Single(provider.Requests);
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
        Assert.All(provider.Requests, prompt =>
        {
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

    public static TheoryData<string> GeneratedRoutes() => [.. Insights.GenerationApp.Routes];

    [Theory, MemberData(nameof(GeneratedRoutes))]
    public async Task EachAccountHasItsOwnTextAndAFailureReturnsNoneOfAnother(string route)
    {
        const string own = "Texto só da primeira conta.";
        using var app = new Insights.GenerationApp();
        foreach (var who in new[] { Insights.GenerationApp.A, Insights.GenerationApp.B }) await app.Thesis(who);
        app.Answers[route] = Insights.GenerationApp.Broken(route, own);
        Assert.Contains(own, (await app.Ask(Insights.GenerationApp.A, route)).Body.ToString());

        // The note is the only one made for everybody, and it has nothing of an account.
        var shared = route.StartsWith("/earnings", StringComparison.Ordinal);
        app.Provider.Reject = true;
        var failed = await app.Ask(Insights.GenerationApp.B, route);
        Assert.Equal(shared ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Equal(shared, failed.Body.ToString().Contains(own));
        if (shared) return;
        app.Provider.Reject = false;
        app.Answers[route] = Insights.GenerationApp.Good(route);
        var second = await app.Ask(Insights.GenerationApp.B, route);
        Assert.True((int)second.Status is 200 or 201);
        Assert.DoesNotContain(own, second.Body.ToString());
        Assert.Contains(own, (await app.Ask(Insights.GenerationApp.A, route)).Body.ToString());
        Assert.All(app.Provider.Requests, sent => Assert.DoesNotContain("@test.com", sent));
    }

    [Theory, MemberData(nameof(GeneratedRoutes))]
    public async Task TheLogHasNoTextNumberOrOwner(string route)
    {
        using var app = new Insights.GenerationApp(null, ("ai.dailyPerOwner", 3m));
        await app.Thesis(Insights.GenerationApp.A, text: "PRIVATE_THESIS");
        foreach (var text in new[] { "PRIVATE_TEXT vale a pena vender.", "PRIVATE_TEXT 77%", "PRIVATE_TEXT" })
        {
            app.Answers[route] = Insights.GenerationApp.Broken(route, text);
            await app.Ask(Insights.GenerationApp.A, route);
        }
        await app.Ask(Insights.GenerationApp.A, route);
        await app.Ask(Insights.GenerationApp.A, Insights.GenerationApp.Routes.First(r => r != route));
        var lines = app.Logs.Lines.ToArray();
        foreach (var decision in new[] { "rejected:Advice", "rejected:Percent", "generated", "stored", "limit:owner" }) Assert.Contains(lines, l => l.Contains(decision));
        Assert.All(lines, line =>
        {
            foreach (var secret in new[] { "PRIVATE_", "@test.com", "ABCD3", "77%", "31.47", "31,5", "7771", "987654" }) Assert.DoesNotContain(secret, line);
        });
    }

    private sealed class Upstream(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Url, JsonElement Body)> Calls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Calls.Add((request.RequestUri!.AbsoluteUri, body.RootElement.Clone()));
            var (status, text) = replies[Math.Min(Calls.Count, replies.Length) - 1];
            return new(status) { Content = new StringContent(text) };
        }
    }

    private sealed class Logs : Microsoft.Extensions.Logging.ILogger<GeminiAiService>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? error, Func<TState, Exception?, string> format) => Lines.Add($"{level} {format(state, error)} {error}");
    }

    [Theory]
    [InlineData(400, """{"error":{"message":"PRIVATE_ERROR","status":"INVALID_ARGUMENT","details":[{"reason":"API_KEY_INVALID"}]}}""", 503, "API_KEY_INVALID")]
    [InlineData(403, """{"error":{"message":"PRIVATE_ERROR","status":"PERMISSION_DENIED","details":[{"reason":"FREE_TIER_VERIFICATION_REQUIRED"}]}}""", 503, "FREE_TIER_VERIFICATION_REQUIRED")]
    [InlineData(403, """{"error":{"message":"Your API key was reported as leaked. PRIVATE_ERROR","status":"PERMISSION_DENIED"}}""", 503, "API_KEY_LEAKED")]
    [InlineData(400, """{"error":{"message":"PRIVATE_ERROR","status":"INVALID_ARGUMENT","details":[{"reason":"PRIVATE_ERROR com texto"}]}}""", 502, "INVALID_ARGUMENT")]
    [InlineData(403, "PRIVATE_ERROR", 503, "403")]
    [InlineData(400, "[]", 502, "400")]
    public async Task ProviderRefusalIsLoggedByCodeAndNeverBlamesTheInvestor(int upstream, string body, int expected, string logged)
    {
        using var provider = new Upstream(((HttpStatusCode)upstream, body));
        var logs = new Logs();
        var service = new GeminiAiService(provider, () => "SECRET_KEY", logs);
        var error = await Assert.ThrowsAsync<GeminiApiException>(() => service.GenerateMarketBriefingAsync(Brief("ACCOUNT_A", 90), default));
        Assert.Equal(expected, error.StatusCode);
        Assert.Single(provider.Calls);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(logged, line);
        Assert.All(new[] { "PRIVATE_ERROR", "SECRET_KEY", "ACCOUNT_A" }, secret =>
        {
            Assert.DoesNotContain(secret, line);
            Assert.DoesNotContain(secret, error.Message);
        });
    }

    [Fact]
    public async Task BusyPrimaryFallsBackWithSupportedThinkingLevelsAndNoSampling()
    {
        var answer = JsonSerializer.Serialize(new
        {
            candidates = new[] { new { content = new { parts = new[] { new { text = Provider.Valid("ok") } } } } }
        });
        using var provider = new Upstream((HttpStatusCode.ServiceUnavailable, "{}"), (HttpStatusCode.OK, answer));
        var service = new GeminiAiService(provider, () => "stub");
        var briefing = Json(await service.GenerateMarketBriefingAsync(Brief("ACCOUNT_A", 90), default)).GetProperty("briefing");
        Assert.True(briefing.GetProperty("usedFallback").GetBoolean());
        Assert.Equal("gemini-3.5-flash-lite", briefing.GetProperty("model").GetString());
        Assert.Collection(provider.Calls,
            call => AssertCall(call, "gemini-4-hydrogen", "low"),
            call => AssertCall(call, "gemini-3.5-flash-lite", "minimal"));

        static void AssertCall((string Url, JsonElement Body) call, string model, string level)
        {
            Assert.EndsWith($"/{model}:generateContent", call.Url);
            var config = call.Body.GetProperty("generationConfig");
            Assert.Equal(level, config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
            Assert.True(config.TryGetProperty("responseSchema", out _));
            Assert.False(config.TryGetProperty("temperature", out _));
        }
    }
}
