using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Api.Security;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class AccessTests
{
    private const string Email = "admin@test.com";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Jobs : IJobReceipts
    {
        private readonly HashSet<string> _runs = [];
        public Task<bool> TryBeginAsync(string run, CancellationToken ct) => Task.FromResult(_runs.Add(run));
    }
    private sealed class Unavailable : IAccountStatus
    {
        public Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken ct) =>
            throw new HttpRequestException("offline");
    }

    private sealed class Revoked : IAccountStatus
    {
        public Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken ct) =>
            Task.FromResult(false);
    }
    private static WebApplicationFactory<Program> Host(IAccountStatus? accounts = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com,admin@test.com");
            builder.UseSetting("Security:AdminEmails", Email);
            builder.UseSetting("Firebase:ProjectId", "demo-identity");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus>(accounts ?? new ActiveAccount());
                services.AddSingleton<IJobReceipts, Jobs>();
            });
        });

    [Fact]
    public async Task EveryMethodAndAliasChecksItsOwnActorAndCapability()
    {
        using var host = Host();
        using var scope = host.Services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var seen = new HashSet<string>();
        foreach (var route in endpoints)
        {
            var path = route.RoutePattern.RawText!.TrimEnd('/');
            if (!path.StartsWith("/api/") && !path.StartsWith("/.well-known/")) continue;
            foreach (var method in route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                var key = method + " " + path;
                Assert.True(seen.Add(key));
                var rule = AccessMatrix.Routes[key];
                Assert.Equal(rule.Policy == "Public", route.Metadata.GetMetadata<IAllowAnonymous>() != null);
                if (rule.Policy == "Public") continue;
                Assert.Equal(rule.Policy, route.Metadata.GetMetadata<IAuthorizeData>()!.Policy);
                var http = new DefaultHttpContext();
                http.SetEndpoint(route);
                http.Request.Method = method;
                async Task<bool> Allows(ClaimsPrincipal p) => (await auth.AuthorizeAsync(p, http, rule.Policy)).Succeeded;
                var valid = rule.Policy == "MarketJob" ? Workload(rule.Capability) : Actor("portfolio:read", firebase: true);
                Assert.True(await Allows(valid), key);
                Assert.False(await Allows(new ClaimsPrincipal()), key);
                Assert.False(await Allows(Actor("unknown")), key);
                Assert.False(await Allows(Actor("portfolio:read", expired: true)), key);
                Assert.False(await Allows(Actor("portfolio:read", verified: false)), key);
                Assert.False(await Allows(Actor("portfolio:read", uid: "")), key);
                if (rule.Policy == "MarketJob")
                {
                    Assert.False(await Allows(Workload(rule.Capability == "job:official" ? "job:fundamentals" : "job:official")));
                    Assert.False(await Allows(Workload(rule.Capability, "refs/heads/topic")));
                    Assert.False(await Allows(Workload(rule.Capability, expired: true)));
                    continue;
                }
                Assert.False(await Allows(Workload("job:official")));
                Assert.Equal(rule.Capability != "firebase",
                    await Allows(Actor(rule.Capability == "identity" ? "openid" : rule.Capability)));
                if (rule.Capability != "identity") Assert.False(await Allows(Actor("openid")));
                http.Request.QueryString = new QueryString("?ownerId=someone-else");
                Assert.False(await Allows(valid));
            }
        }
        Assert.Equal(AccessMatrix.Routes.Keys.Order(), seen.Order());
        var unknown = new DefaultHttpContext();
        Assert.False((await auth.AuthorizeAsync(Actor("portfolio:read"), unknown, "AllowlistedInvestor")).Succeeded);
    }

    // The whole book leaving, or rows of it being replaced or brought back from a copy. The rest follows the token.
    [Fact]
    public void OnlyBulkPortfolioOperationsAskForTheAccountOnEveryCall() =>
        Assert.Equal(new[]
        {
            "GET /api/v1/portfolio/export",
            "GET /api/v1/portfolio/reset/{id}",
            "POST /api/v1/portfolio/reset",
            "POST /api/v1/portfolio/reset/{id}/restore",
            "POST /api/v1/portfolio/statements/import",
            "POST /api/v1/portfolio/statements/migrations/{id}/revert"
        }, AccessMatrix.Routes.Where(r => r.Key.Contains(" /api/v1/portfolio") && r.Value.Revalidate)
            .Select(r => r.Key).Order(StringComparer.Ordinal));

    private static ClaimsPrincipal Actor(string grant, bool firebase = false, bool expired = false, bool verified = true, string uid = Email) =>
        new(new ClaimsIdentity(new Dictionary<string, string>
        {
            ["iss"] = firebase ? "https://securetoken.google.com/demo-identity" : "comprei-no-topo-oauth",
            ["email"] = Email,
            ["sub"] = uid,
            ["email_verified"] = verified.ToString(),
            ["scope"] = grant,
            ["client_id"] = "comprei-no-topo-flutter",
            ["token_use"] = "access",
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 1).ToUnixTimeSeconds().ToString(),
            ["auth_time"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds().ToString()
        }.Select(x => new Claim(x.Key, x.Value)), "test"));

    private static ClaimsPrincipal Workload(string cap, string branch = "refs/heads/main", bool expired = false)
    {
        var workflow = cap switch { "job:official" => "sync-official-market-data", "job:fundamentals" => "sync-portfolio-fundamentals", "job:alerts" => "evaluate-alerts", _ => "sync-investor-flow" };
        return new(new ClaimsIdentity(new Dictionary<string, string>
        {
            ["iss"] = JobIdentity.Issuer,
            ["aud"] = JobIdentity.Audience,
            ["ref"] = branch,
            ["repository_id"] = "1504154265",
            ["repository"] = "brunoborghi/comprei-no-topo-api",
            ["workflow_ref"] = $"brunoborghi/comprei-no-topo-api/.github/workflows/{workflow}.yml@{branch}",
            ["event_name"] = "schedule",
            ["run_id"] = "123",
            ["run_attempt"] = "1",
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 1).ToUnixTimeSeconds().ToString()
        }.Select(x => new Claim(x.Key, x.Value)), "job"));
    }

    [Fact]
    public async Task HttpEnforcesExpiryGrantRevocationAndRejectsFormerCronCredential()
    {
        using var host = Host(new Revoked());
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("X-Sync-Secret", "obsolete");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/v1/admin/market/sync-official", null)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(Email, true, "portfolio:read", -1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/auth/me")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(Email, true, "portfolio:read"));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/api/v1/portfolio/reconcile", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/admin/system/status")).StatusCode);
        var denied = await http.GetAsync("/api/v1/portfolio/export");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("ACCESS_REVOKED", await denied.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/api/v1/admin/market/sync-official", null)).StatusCode);
        var health = await http.GetStringAsync("/api/health");
        Assert.DoesNotContain("Configured", health);
    }

    [Fact]
    public async Task SignedWorkloadReachesOnlyItsWorkflowOnce()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "offline-identity" };
        using var root = Host();
        using var host = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Market:PauseOfficialPublication", "true");
            builder.ConfigureTestServices(services =>
                services.PostConfigure<JwtBearerOptions>("GitHubJob", options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = JobIdentity.Issuer };
                    configuration.SigningKeys.Add(key);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                }));
        });
        using var http = host.CreateClient();
        void Sign(string audience)
        {
            var identity = Workload("job:official");
            var signed = new JwtSecurityToken(JobIdentity.Issuer, audience,
                identity.Claims.Where(c => c.Type is not ("iss" or "aud" or "exp")),
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(2),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            http.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(signed));
        }
        const string path = "/api/v1/admin/market/sync-official";
        Sign("wrong-target");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(path, null)).StatusCode);
        Sign(JobIdentity.Audience);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/api/v1/admin/market/sync-fundamentals", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/portfolio")).StatusCode);
        var first = await http.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Contains("publication_paused", await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(path, null)).StatusCode);
    }

    private sealed class Evaluated : IAlertsEvaluator
    {
        public int Calls;
        public Task<SourceReading<AlertsEvaluation>> EvaluateAsync(CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<SourceReading<AlertsEvaluation>>(new AlertsEvaluation(4, 3, 2, 1));
        }
    }

    /// Only its own workflow reaches it.
    [Fact]
    public async Task TheAlertsRouteRefusesEveryoneButItsJob()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "offline-identity" };
        using var root = Host();
        var alerts = new Evaluated();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IAlertsEvaluator>(alerts).PostConfigure<JwtBearerOptions>("GitHubJob", options =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = JobIdentity.Issuer };
                configuration.SigningKeys.Add(key);
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            })));
        using var http = host.CreateClient();
        const string path = "/api/v1/admin/alerts/evaluate";
        async Task<HttpStatusCode> As(string? token)
        {
            http.DefaultRequestHeaders.Authorization = token is null ? null : new("Bearer", token);
            using var response = await http.PostAsync(path, null);
            return response.StatusCode;
        }
        string Job(string capability) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(JobIdentity.Issuer, JobIdentity.Audience,
            Workload(capability).Claims.Where(c => c.Type is not ("iss" or "aud" or "exp")), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(2),
            new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        Assert.Equal(HttpStatusCode.Unauthorized, await As(null));
        Assert.Equal(HttpStatusCode.Forbidden, await As(AdminDividendHttpTests.MintToken("user@test.com", false)));
        Assert.Equal(HttpStatusCode.Forbidden, await As(AdminDividendHttpTests.MintToken(Email, true)));
        Assert.Equal(HttpStatusCode.Forbidden, await As(Job("job:official")));

        Assert.Equal(0, alerts.Calls);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Job("job:alerts"));
        using var evaluated = await http.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.OK, evaluated.StatusCode);
        Assert.True(evaluated.Headers.CacheControl is { Private: true, NoStore: true });
        using var body = JsonDocument.Parse(await evaluated.Content.ReadAsStringAsync());
        Assert.Equal("""{"evaluated":4,"fired":3,"pushed":2,"failed":1}""", body.RootElement.GetRawText());
        Assert.Equal(1, alerts.Calls);
    }

    [Fact]
    public async Task SensitiveOperationsFailClosedWhenIdentityCannotBeRevalidated()
    {
        using var host = Host(new Unavailable());
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(Email, true));
        using var response = await http.GetAsync("/api/v1/portfolio/export");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("IDENTITY_UNAVAILABLE", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public void OAuthClientOriginAndRedirectAreExplicit()
    {
        var auth = new OAuthPkceService(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["PUBLIC_API_ORIGIN"] = "https://api.example.test",
                ["Security:CorsAllowedOrigins"] = "https://app.example.test",
                ["OAUTH_REDIRECT_URIS"] = "scalar-sandbox=https://api.example.test/callback"
            }).Build());
        Assert.False(auth.IsAllowedClient("comprei-no-topo-web"));
        Assert.False(auth.IsAllowedOrigin("http://localhost:3000"));
        Assert.False(auth.IsAllowedOrigin("https://app.example.test:8443"));
        Assert.True(auth.IsAllowedOrigin("https://app.example.test"));
        Assert.True(auth.IsAllowedRedirectUri("https://api.example.test/callback", "scalar-sandbox"));
        Assert.False(auth.IsAllowedRedirectUri("https://api.example.test/callback", "comprei-no-topo-flutter"));
        Assert.False(auth.IsAllowedRedirectUri("compreinotopo://auth/callback-other", "comprei-no-topo-flutter"));
        Assert.False(OAuthPkceService.ValidScopes("portfolio:read unknown"));
    }

    [Fact]
    public void AccountLookupRequiresCorrectIdentityAndCurrentSession()
    {
        var account = JsonSerializer.SerializeToElement(new
        {
            users = new[]{new
            {localId="A",email=Email,emailVerified=true,disabled=false,validSince="100"}}
        });
        Assert.True(FirebaseAccountStatus.IsCurrent(account, "A", Email, 100));
        Assert.False(FirebaseAccountStatus.IsCurrent(account, "A", Email, 99));
        Assert.False(FirebaseAccountStatus.IsCurrent(account, "B", Email, 200));
        Assert.False(FirebaseAccountStatus.IsCurrent(account, "A", "other@test.com", 200));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Identity"), IntegrationFact("TEST_IDENTITY")]
    public async Task SharedStoreAdmitsOnlyOneReplicaAndRejectsExpiredCode()
    {
        Assert.Equal("127.0.0.1:18582", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var clock = new Clock();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:AllowedEmails"] = Email,
            ["OAuth:JwtSecret"] = AdminDividendHttpTests.JwtSecret
        }).Build();
        var issuer = new OAuthPkceService(config, clock);
        var second = new OAuthPkceService(config, clock);
        FirestoreAccessStore Replica() => new(new FirestoreDbFactory(new FirestoreDbBuilder
        {
            ProjectId = "demo-cnt-identity",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build()), clock);
        var a = Replica();
        var b = Replica();
        const string client = "comprei-no-topo-flutter", redirect = "compreinotopo://auth/callback";
        var verifier = new string('v', 64);
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        Task<string> Issue() => issuer.IssueAuthorizationCodeAsync(a, client, redirect, challenge, "portfolio:read",
            "A", Email, "Demo", clock.Now.ToUnixTimeSeconds(), default);
        var code = await Issue();
        var results = await Task.WhenAll(issuer.ExchangeCodeAsync(a, code, client, redirect, verifier, default),
            second.ExchangeCodeAsync(b, code, client, redirect, verifier, default));
        Assert.Single(results, x => x.Success);
        Assert.False((await second.ExchangeCodeAsync(b, code, client, redirect, verifier, default)).Success);
        var late = await Issue();
        clock.Now = clock.Now.AddMinutes(2);
        Assert.False((await second.ExchangeCodeAsync(b, late, client, redirect, verifier, default)).Success);
        Assert.Single(await Task.WhenAll(a.TryBeginAsync("run/1", default), b.TryBeginAsync("run/1", default)), x => x);
    }
}
