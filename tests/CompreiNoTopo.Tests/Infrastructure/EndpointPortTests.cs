using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Auth;
using Microsoft.IdentityModel.Tokens;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Tests.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    private sealed class LocalCodes : ICodeStore
    {
        private readonly Dictionary<string, PendingAuthCode> entries = [];
        public Task SaveAsync(string code, PendingAuthCode entry, CancellationToken ct)
        {
            entries.Add(code, entry);
            return Task.CompletedTask;
        }
        public Task<PendingAuthCode?> ConsumeAsync(string code, CancellationToken ct) =>
            Task.FromResult(entries.Remove(code, out var entry) ? entry : null);
    }

    [Theory]
    [InlineData("/api/oauth")]
    [InlineData("/api/v1/oauth")]
    public async Task SignInPortsPreserveFirebaseOnlyIssuanceAndOneTimeExchange(string prefix)
    {
        using var host = Host(s => s.AddSingleton<ICodeStore>(new LocalCodes()));
        using var client = Client(host);
        const string id = "comprei-no-topo-flutter", redirect = "compreinotopo://auth/callback";
        var verifier = new string('v', 64);
        var challenge = Base64UrlEncoder.Encode(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(verifier)));
        var request = new IssueCodeRequest(id, redirect, challenge, null, "market:read");
        // An OAuth session cannot issue a second grant through the Firebase-only endpoint.
        using var denied = await client.PostAsJsonAsync(prefix + "/authorize/issue", request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var scope = host.Services.CreateScope();
        var codes = scope.ServiceProvider.GetRequiredService<IAuthorizationCodes>();
        var code = await codes.IssueAsync(id, redirect, challenge, "market:read", "synthetic", "user@test.com",
            "Test", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), default);
        var exchange = new TokenExchangeRequest("authorization_code", code, id, redirect, verifier);
        using var anonymous = host.CreateClient();
        using var result = await anonymous.PostAsJsonAsync(prefix + "/token", exchange);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var payload = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("market:read", payload.GetProperty("scope").GetString());
        Assert.Equal("Bearer", payload.GetProperty("token_type").GetString());
        using var repeated = await anonymous.PostAsJsonAsync(prefix + "/token", exchange);
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.Equal("invalid_grant", (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    private sealed class QuoteBatches : OfflineQuoteProvider
    {
        public List<int> Sizes { get; } = [];

        public override Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Sizes.Add(tickers.Length);
            return Task.FromResult(tickers.ToDictionary(t => t, t =>
                new LiveQuoteEntry(t, 20, null, "BRL", "synthetic", "2026-01-01")));
        }
    }

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task QuoteRoutesAuthorizeBeforeReadingAndRespectBatchLimit(string prefix)
    {
        var provider = new QuoteBatches();
        using var host = Host(s => s.AddSingleton<ILiveQuoteProvider>(provider));
        using var anonymous = host.CreateClient();
        using var client = Client(host);
        var route = prefix + "/quotes?tickers=";
        var symbols = string.Join(',', Enumerable.Range(1, 105).Select(i => "T" + i));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route + "T1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + symbols + ",T106")).StatusCode);
        Assert.Empty(provider.Sizes);
        var result = await client.GetFromJsonAsync<JsonElement>(route + symbols + ",t1,xx..yy");
        Assert.Equal(new[] { 35, 35, 35 }, provider.Sizes);
        Assert.Equal(105, result.GetProperty("requestedCount").GetInt32());
        Assert.Equal(105, result.GetProperty("liveCount").GetInt32());
        Assert.Equal(20, result.GetProperty("quotes").GetProperty("T1").GetProperty("price").GetDouble());
        Assert.True(result.GetProperty("fetchedAt").TryGetDateTimeOffset(out _));
    }

    private sealed class AnalysisStub : IInvestorAnalysis
    {
        public AnalyzeAssetRequest? Received { get; private set; }
        public object GetStatus() => new { configured = true };
        public Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct)
        {
            Received = body;
            throw new AnalysisUnavailableException(429, "quota");
        }
        public Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("/api/v1/ai")]
    [InlineData("/api/ai")]
    public async Task AnalysisUsesTrustedContextAndMapsTheProviderFailure(string prefix)
    {
        var analysis = new AnalysisStub();
        using var host = Host(s => s.AddSingleton<IInvestorAnalysis>(analysis));
        using var client = Client(host);
        using var response = await client.PostAsJsonAsync(prefix + "/analyze-asset", new
        {
            ticker = "SYN",
            assetClass = "Stocks EUA",
            score = 90,
            valuation = new { value = 20 },
            fundamentals = new { pl = 1 },
            dreSummary = new[] { 1 }
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal("quota", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var request = Assert.IsType<AnalyzeAssetRequest>(analysis.Received);
        Assert.Null(request.Score);
        Assert.Null(request.Valuation);
        Assert.Null(request.Fundamentals);
        Assert.Null(request.DreSummary);
    }

    private sealed class ProfileSource : IMarketDiscovery, IOfficialIndicatorsReader, IConsolidatedMarketReader
    {
        public bool IsBrapiTokenConfigured => false;
        public DateTimeOffset Collected { get; set; } = DateTimeOffset.UtcNow;
        public Task<OfficialIndicators?> Read(string ticker, string category, CancellationToken ct)
        {
            var indicators = new OfficialIndicators(ticker, category, "official", Collected);
            indicators.Add("roePct", 12.5, "%", "synthetic");
            return Task.FromResult<OfficialIndicators?>(indicators);
        }
        public Task<ConsolidatedMarket?> ReadAsync(string ticker, string? category, CancellationToken ct)
            => Task.FromResult<ConsolidatedMarket?>(null);
        public Task<DynamicAssetProfilePayload?> GetDynamicAssetProfileAsync(string ticker, CancellationToken ct)
            => Task.FromResult<DynamicAssetProfilePayload?>(new(ticker, "Synthetic", "Stocks EUA", "Tech",
                "NASDAQ", "USD", 1, null, [], null, null, null, [], new(null, null, null, null, null, null, null, null),
                [], "market", false, "2026-01-01"));
        public Task<List<ServerCorporateEvent>> ReadEventsAsync(string ticker, string range, CancellationToken ct)
            => Task.FromResult<List<ServerCorporateEvent>>([new("one", ticker, "dividend", "2026-02-01",
                null, 1, null, null, null, "BRL", "synthetic", "test")]);
        public Task<List<SearchResultItem>> GetUnifiedSearchAsync(string query, string? marketFilter, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<object> GetCatalogAsync(string market, string? search, string? sector, int limit, int page,
            CancellationToken ct, string? cursor) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("/api/v1/market")]
    [InlineData("/api/market")]
    public async Task MarketEndpointsPreserveEventKeysAndIgnoreStaleOfficialRatios(string prefix)
    {
        var source = new ProfileSource();
        using var host = Host(s =>
        {
            s.AddSingleton<IMarketDiscovery>(source);
            s.AddSingleton<IOfficialIndicatorsReader>(source);
            s.AddSingleton<IConsolidatedMarketReader>(source);
        });
        using var client = Client(host);
        var events = await client.GetFromJsonAsync<JsonElement>(prefix + "/events?tickers=SYN3.SA,syn3,TD-01&range=invalid");
        Assert.Equal("5y", events.GetProperty("range").GetString());
        Assert.Equal(1, events.GetProperty("tickersCount").GetInt32());
        Assert.Equal(1, events.GetProperty("totalEvents").GetInt32());
        Assert.Equal(1, events.GetProperty("eventsByTicker").GetProperty("SYN3").GetArrayLength());
        var profile = await client.GetFromJsonAsync<JsonElement>(prefix + "/profile/syn");
        Assert.Equal("market+official", profile.GetProperty("source").GetString());
        Assert.Equal(12.5, profile.GetProperty("fundamentals").GetProperty("roePct").GetDouble());
        source.Collected = source.Collected.AddDays(-2);
        profile = await client.GetFromJsonAsync<JsonElement>(prefix + "/profile/syn");
        Assert.Equal("market", profile.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("fundamentals").GetProperty("roePct").ValueKind);
        var fundamentals = await client.GetFromJsonAsync<JsonElement>(prefix + "/fundamentals/syn");
        Assert.True(fundamentals.GetProperty("stale").GetBoolean());
        Assert.False(fundamentals.TryGetProperty("cnpj", out _));
    }
}
