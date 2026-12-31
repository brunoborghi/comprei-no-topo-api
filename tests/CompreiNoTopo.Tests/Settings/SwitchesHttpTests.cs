using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Tests.Application;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

/// Each switch and limit, on and off in the same process.
public sealed class SwitchesHttpTests : IDisposable
{
    private const string Admin = "a@example.com", Portfolio = "/api/v1/portfolio/";
    private readonly MemorySettingsStore _store = new();
    private readonly PortfolioUseCasesTests.FakePortfolioRepository _book = new();
    private readonly Analysis _ai = new();
    private readonly Media _news = new();
    private readonly WebApplicationFactory<Program> _root = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;

    private sealed class Analysis : IInvestorAnalysis
    {
        public int Calls;
        public object GetStatus() => new { configured = true, primaryModel = "gemini-test", primaryInCooldown = false };
        public Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct) => Answer();
        public Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct) => Answer();
        public Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct) => Answer();
        private Task<object> Answer()
        {
            Calls++;
            return Task.FromResult<object>(new { ok = true });
        }
    }

    private sealed class Media : IMarketMedia
    {
        private readonly NewsItemDto _item = new("1", "Synthetic", "Paper", null, null, "Mercado", [], "rss");
        public int Calls;
        public Task<NewsPage> ReadNewsAsync(NewsQuery query, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new NewsPage([_item], 1, 20, 1, false,
                new { status = "partial" }, "2026-12-31T12:00:00Z"));
        }
        public Task<LogoProxyResult> GetLogoAsync(string ticker, CancellationToken ct) => throw new NotSupportedException();
    }

    public SwitchesHttpTests()
    {
        _host = Host(_root);
        _client = Client(_host);
    }

    private WebApplicationFactory<Program> Host(WebApplicationFactory<Program> root, params (string Name, string Value)[] deploy) =>
        root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", Admin);
            builder.UseSetting("Security:AdminEmails", Admin);
            foreach (var (name, value) in deploy) builder.UseSetting(name, value);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton<ISettingsStore>(_store);
                services.AddSingleton<IPortfolioReader>(_book);
                services.AddSingleton<IPortfolioCommitter>(_book);
                services.AddSingleton<IPortfolioProjection>(_book);
                services.AddSingleton<IOperationReceipts>(_book);
                services.AddSingleton<IInvestorAnalysis>(_ai);
                services.AddSingleton<IMarketMedia>(_news);
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new Offline()));
            });
        });

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(Admin, true,
            "admin:write portfolio:read portfolio:write ai:analyze market:read"));
        return client;
    }

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        _root.Dispose();
    }

    /// Null goes back to the deploy or to the default.
    private async Task Set(string key, object? value)
    {
        using var response = await _client.PutAsJsonAsync("/api/v1/admin/config",
            new { baseRevision = _store.Stored.Revision, changes = new Dictionary<string, object?> { [key] = value } });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<(HttpStatusCode Status, string Body)> Ask(HttpMethod method, string path, object? body = null, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await (client ?? _client).SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Theory]
    [InlineData("flags.pauseImports", "Portfolio:PauseImports", "POST", "import")]
    [InlineData("flags.pauseImports", "Portfolio:PauseImports", "POST", "statements/import")]
    [InlineData("flags.pauseImports", "Portfolio:PauseImports", "POST", "statements/migrations/op/revert")]
    [InlineData("flags.pauseImports", "Portfolio:PauseImports", "POST", "imports/op")]
    [InlineData("flags.pauseTransactions", "Portfolio:PauseTransactions", "DELETE", "transactions/none")]
    [InlineData("flags.pauseTransactions", "Portfolio:PauseTransactions", "POST", "import")]
    [InlineData("flags.pauseTransactions", "Portfolio:PauseTransactions", "POST", "reconcile")]
    public async Task APauseRefusesTheNextCommandAsTheVariableDoesAndIsUndone(string key, string variable, string method, string path)
    {
        Task<(HttpStatusCode Status, string Body)> Command(HttpClient? client = null) =>
            Ask(new(method), Portfolio + path, method == "POST" ? new { rows = Array.Empty<object>() } : null, client);

        var open = await Command();
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, open.Status);
        await Set(key, true);
        var paused = await Command();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, paused.Status);
        await Set(key, false);
        Assert.Equal(open.Status, (await Command()).Status);

        await Set(key, null);
        using var root = new WebApplicationFactory<Program>();
        using var deployed = Host(root, (variable, "true"));
        using var client = Client(deployed);
        Assert.Equal(paused, await Command(client));
        // The platform comes before the deploy.
        await Set(key, false);
        await deployed.Services.GetRequiredService<ISettings>().ReadAsync(default);
        Assert.Equal(open.Status, (await Command(client)).Status);
    }

    [Theory]
    [InlineData("flags.riskEnabled", "risk", "fire")]
    [InlineData("flags.fireEnabled", "fire", "risk")]
    public async Task AReportLeavesThePortfolioAndComesBack(string key, string report, string other)
    {
        var basis = await _book.ReadCompleteAsync("test", default);
        var line = ObservedReturns.Link("portfolio", "BRL", [
            new("2026-01", 100, 100, 100, 100, 0, null, null, "close", "ptax"), new("2026-02", 110, 100, 0, 0, 0, null, null, "close")]);
        var summary = ObservedReturns.Project(PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [], []),
            new("returns.v1", "current", "2026-02-28", "modified_dietz_monthly", line, [], [], 1));
        await _book.CommitAsync(basis, [], null, [], summary, default);

        async Task<(bool Report, bool Other)> Read()
        {
            var (status, body) = await Ask(HttpMethod.Get, Portfolio);
            Assert.True(status == HttpStatusCode.OK, body);
            bool Has(string name) => Json(body).TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object;
            return (Has(report), Has(other));
        }
        Assert.Equal((true, true), await Read());
        await Set(key, false);
        Assert.Equal((false, true), await Read());
        await Set(key, true);
        Assert.Equal((true, true), await Read());
    }

    [Theory]
    [InlineData("/api/v1/ai")]
    [InlineData("/api/ai")]
    public async Task WithTheAiOffNoModelIsCalledAndTheStatusSaysWhoTurnedItOff(string prefix)
    {
        var on = await Ask(HttpMethod.Get, prefix + "/status");
        Assert.Equal("""{"configured":true,"primaryModel":"gemini-test","primaryInCooldown":false}""", on.Body);
        await Set("flags.aiEnabled", false);
        foreach (var route in new[] { "/analyze-asset", "/market-briefing", "/analyze-import" })
        {
            // The answer of today without a key: 503 and an error.
            var (status, body) = await Ask(HttpMethod.Post, prefix + route, new { ticker = "PETR4", assetClass = "FIIs" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal("IA desligada pelo administrador.", Json(body).GetProperty("error").GetString());
            Assert.Single(Json(body).EnumerateObject());
        }
        Assert.Equal(0, _ai.Calls);
        var off = Json((await Ask(HttpMethod.Get, prefix + "/status")).Body);
        Assert.False(off.GetProperty("configured").GetBoolean());
        Assert.Equal("disabled_by_admin", off.GetProperty("reason").GetString());
        Assert.Equal("gemini-test", off.GetProperty("primaryModel").GetString());

        await Set("flags.aiEnabled", true);
        Assert.Equal(on, await Ask(HttpMethod.Get, prefix + "/status"));
        Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Post, prefix + "/market-briefing", new { })).Status);
        Assert.Equal(1, _ai.Calls);
    }

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task WithTheNewsOffTheListIsEmptyAndHasTheReason(string prefix)
    {
        var on = await Ask(HttpMethod.Get, prefix + "/news?feedVersion=3");
        await Set("flags.newsEnabled", false);
        var (status, text) = await Ask(HttpMethod.Get, prefix + "/news?feedVersion=3&page=2&limit=500");
        Assert.Equal(HttpStatusCode.OK, status);
        var body = Json(text);
        Assert.Equal(["items", "page", "limit", "total", "cached", "coverage", "fetchedAt"], body.EnumerateObject().Select(p => p.Name));
        Assert.Empty(body.GetProperty("items").EnumerateArray());
        Assert.Equal((2, 100, 0), (body.GetProperty("page").GetInt32(), body.GetProperty("limit").GetInt32(), body.GetProperty("total").GetInt32()));
        // Not "unavailable": that is a source that failed, and the app offers to try again.
        Assert.Equal(("disabled", "disabled_by_admin"), (body.GetProperty("coverage").GetProperty("status").GetString(),
            body.GetProperty("coverage").GetProperty("reason").GetString()));
        Assert.Equal(1, _news.Calls);
        // What was refused before is still refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(HttpMethod.Get, prefix + "/news?feedVersion=3&minImportance=9")).Status);

        await Set("flags.newsEnabled", true);
        Assert.Equal(on, await Ask(HttpMethod.Get, prefix + "/news?feedVersion=3"));
    }

    [Fact]
    public async Task TheMainSourceOfB3ChangesOnlyWhenSomeoneChoseIt()
    {
        var sources = _host.Services.GetRequiredService<MarketSourcePolicy>();
        MarketSource First(MarketData data) => sources.Order(MarketOrigin.B3, data)[0];
        // Without a choice each kind keeps its own order. The ones here have moved to the one of "brapi".
        Assert.Equal((MarketSource.Brapi, MarketSource.Brapi), (First(MarketData.Quote), First(MarketData.Dividends)));
        await Set("market.b3Primary", "brapi");
        Assert.Equal((MarketSource.Brapi, MarketSource.Brapi), (First(MarketData.Quote), First(MarketData.Dividends)));
        await Set("market.b3Primary", "yahoo");
        Assert.Equal((MarketSource.Yahoo, MarketSource.B3), (First(MarketData.Quote), First(MarketData.Dividends)));
        await Set("market.b3Primary", null);
        Assert.Equal((MarketSource.Brapi, MarketSource.Brapi), (First(MarketData.Quote), First(MarketData.Dividends)));

        using var root = new WebApplicationFactory<Program>();
        using var deployed = Host(root, ("MARKET_B3_PRIMARY", "yahoo"));
        Assert.Equal(MarketSource.Yahoo, deployed.Services.GetRequiredService<MarketSourcePolicy>().Order(MarketOrigin.B3, MarketData.Quote)[0]);
    }

    [Fact]
    public async Task TheBulletinOfB3IsAskedOnlyWhileItIsOn()
    {
        var bulletin = _host.Services.GetRequiredService<CompreiNoTopo.Infrastructure.Intelligence.B3InvestorFlow>();
        Assert.False(bulletin.Enabled);
        await Set("flags.bdiEnabled", true);
        Assert.True(bulletin.Enabled);
        await Set("flags.bdiEnabled", false);
        Assert.False(bulletin.Enabled);

        await Set("flags.bdiEnabled", null);
        using var root = new WebApplicationFactory<Program>();
        using var deployed = Host(root, ("Market:BdiEnabled", "true"));
        Assert.True(deployed.Services.GetRequiredService<CompreiNoTopo.Infrastructure.Intelligence.B3InvestorFlow>().Enabled);
    }

    /// The app shows the notice. The clean-up job has its own variable, and no route of the API closes.
    [Fact]
    public async Task MaintenanceIsANoticeForTheApp()
    {
        async Task<bool> Notice() => Json((await Ask(HttpMethod.Get, "/api/v1/config")).Body)
            .GetProperty("values").GetProperty("flags.maintenance").GetBoolean();
        Assert.False(await Notice());
        await Set("flags.maintenance", true);
        Assert.True(await Notice());
        Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Get, Portfolio)).Status);
        await Set("flags.maintenance", false);
        Assert.False(await Notice());
    }

    [Fact]
    public async Task TheAiLimitOfTheMinuteFollowsTheSetting()
    {
        Task<(HttpStatusCode Status, string Body)> Call() => Ask(HttpMethod.Post, "/api/v1/ai/market-briefing", new { });
        Assert.Equal(HttpStatusCode.OK, (await Call()).Status);
        await Set("limits.rate.aiPerMinute", 1);
        Assert.Equal(HttpStatusCode.OK, (await Call()).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Call()).Status);
        // The other routes have their own count.
        Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Get, "/api/v1/ai/status")).Status);
        await Set("limits.rate.aiPerMinute", 2);
        Assert.Equal(HttpStatusCode.OK, (await Call()).Status);
    }

    [Theory]
    [InlineData("limits.rate.apiPerMinute", 60, "/api/v1/ai/status")]
    [InlineData("limits.rate.globalPerMinute", 240, "/api/health")]
    public async Task TheOtherLimitsOfTheMinuteFollowTheSetting(string key, int limit, string path)
    {
        await Set(key, limit);
        for (var i = 0; i < limit; i++) Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Get, path)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Ask(HttpMethod.Get, path)).Status);
    }

    [Fact]
    public async Task TheProbeIsLimitedWithoutReadingTheStore()
    {
        Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Get, "/api/health")).Status);
        await Task.Delay(200);
        Assert.Equal(0, _store.Reads);
    }
}
