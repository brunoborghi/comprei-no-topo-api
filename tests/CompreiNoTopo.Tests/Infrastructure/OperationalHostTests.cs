using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class OperationalHostTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public void SharedCacheRequiresAnExplicitSize()
    {
        var cache = factory.Services.GetRequiredService<IMemoryCache>();
        Assert.Equal(512, factory.Services.GetRequiredService<IOptions<MemoryCacheOptions>>().Value.SizeLimit);
        Assert.Throws<InvalidOperationException>(() => cache.Set("unbounded", 0));
        cache.Store("bounded", 1);
        Assert.Equal(1, cache.Get<int>("bounded"));
    }

    [Theory]
    [InlineData("/api/health")]
    [InlineData("/api/v1/health")]
    public async Task HealthIsPublicAndPreservesPayloadWithoutResolvingFirestore(string path)
    {
        using var host = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddSingleton<FirestoreDbFactory>(_ => throw new InvalidOperationException("Unexpected Firestore access"))));
        using var client = host.CreateClient();
        using var body = JsonDocument.Parse(await client.GetStringAsync(path));
        var root = body.RootElement;
        Assert.Equal(8, root.EnumerateObject().Count());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal("comprei-no-topo-api-dotnet10", root.GetProperty("service").GetString());
        Assert.Equal("3.0.0", root.GetProperty("version").GetString());
        Assert.Equal(".NET 10", root.GetProperty("runtime").GetString());
        Assert.Equal("clean-architecture", root.GetProperty("architecture").GetString());
        Assert.Equal("oauth2-pkce+firebase-oidc-allowlist+rbac", root.GetProperty("authMode").GetString());
        Assert.Equal("/scalar", root.GetProperty("scalarUrl").GetString());
        Assert.True(root.GetProperty("timestamp").TryGetDateTimeOffset(out _));
    }

    [Fact]
    public async Task FailedHealthCheckDoesNotExposeDiagnostics()
    {
        using var host = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddHealthChecks().AddCheck("failure", () => HealthCheckResult.Unhealthy("sensitive diagnostics"))));
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(500, "application/json")]
    [InlineData(413, "text/html")]
    public async Task ProblemDetailsPreservesStatusAndHidesException(int status, string accept)
    {
        const string sensitive = "private-message";
        using var host = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddScoped<IInvestorSignIn>(_ => throw (status == 500
                ? new InvalidOperationException(sensitive) : new BadHttpRequestException(sensitive, status)))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        using var response = await client.GetAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(sensitive, text);
        using var body = JsonDocument.Parse(text);
        var root = body.RootElement;
        Assert.Equal(status, root.GetProperty("status").GetInt32());
        Assert.Equal("about:blank", root.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("traceId").GetString()));
        Assert.False(root.TryGetProperty("detail", out _));
        Assert.False(root.TryGetProperty("exception", out _));
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("rehearsal")]
    public async Task WorkerChecksOwnPeerOnItsHealthRoute(string role)
    {
        using var host = factory.WithWebHostBuilder(web =>
            web.UseSetting("Jobs:Role", role).UseSetting("Proxy:KnownProxies", "192.0.2.8"));
        var context = await host.Server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.8");
            http.Request.Method = "GET";
            http.Request.Path = "/api/health";
            http.Request.Scheme = "http";
            http.Request.Headers["X-Cnt-Proxy-Probe"] = "1";
            http.Request.Headers["X-Forwarded-Proto"] = "https";
            http.Request.Headers["X-Forwarded-For"] = "203.0.113.8";
        });
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers["X-Cnt-Proxy-Verified"].ToString());
    }

    [Theory]
    [InlineData("192.0.2.1", "https", "203.0.113.8", true)]
    [InlineData("::ffff:192.0.2.1", "https", "198.51.100.4, 203.0.113.8", true)]
    [InlineData("192.0.2.2", "https", "203.0.113.8", false)]
    [InlineData("192.0.2.1", "http", "203.0.113.8", false)]
    [InlineData("192.0.2.1", "https", "invalid", false)]
    [InlineData("192.0.2.1", "https", "", false)]
    [InlineData("127.0.0.2", "https", "203.0.113.8", false)]
    public async Task DeploymentProofRequiresActualTrustedHop(string peer, string proto, string chain, bool verified)
    {
        using var host = factory.WithWebHostBuilder(web => web.UseSetting("Proxy:KnownProxies", "192.0.2.1"));
        var context = await host.Server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            http.Request.Method = "GET";
            http.Request.Path = "/api/v1/health";
            http.Request.Scheme = "http";
            http.Request.Headers["X-Cnt-Proxy-Probe"] = "1";
            http.Request.Headers["X-Cnt-Proxy-Verified"] = "1";
            http.Request.Headers["X-Original-For"] = "192.0.2.1";
            http.Request.Headers["X-Forwarded-For"] = chain;
            http.Request.Headers["X-Forwarded-Proto"] = proto;
        });
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(verified ? "1" : "", context.Response.Headers["X-Cnt-Proxy-Verified"].ToString());
        if (verified) Assert.Equal("203.0.113.8", context.Connection.RemoteIpAddress?.ToString());
    }

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.1", "https", "203.0.113.10")]
    [InlineData("192.0.2.2", "192.0.2.1", "http", "192.0.2.2")]
    [InlineData("192.0.2.2", "", "http", "192.0.2.2")]
    [InlineData("192.0.2.1", "192.0.2.1,203.0.113.10", "https", "203.0.113.10")]
    public async Task OnlyTrustedPeerMayForwardOneHopAndNeverHost(string peer, string allowed, string scheme, string address)
    {
        using var host = factory.WithWebHostBuilder(web =>
            web.UseSetting("Proxy:KnownProxies", allowed).UseSetting("FORWARDEDHEADERS_ENABLED", "true"));
        var context = await host.Server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            http.Request.Path = "/api/health";
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("api.example");
            http.Request.Headers["X-Forwarded-For"] = "10.0.0.1, 203.0.113.10";
            http.Request.Headers["X-Forwarded-Proto"] = "http, https";
            http.Request.Headers["X-Forwarded-Host"] = "untrusted.example";
        });
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(scheme, context.Request.Scheme);
        Assert.Equal(address, context.Connection.RemoteIpAddress?.ToString());
        Assert.Equal("api.example", context.Request.Host.Host);
        Assert.False(context.Response.Headers.ContainsKey("X-Cnt-Proxy-Verified"));
    }
}
