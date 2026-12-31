using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The pause only engages when the refusal reaches the code. These go through the resilience the host registers.
public sealed class BrapiPipelineTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private sealed class Provider(HttpStatusCode status, bool retryAfter) : HttpMessageHandler
    {
        private int _asked;
        public int Asked => _asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "brapi.dev")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            Interlocked.Increment(ref _asked);
            var response = new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent("{\"error\":true}", Encoding.UTF8, "application/json")
            };
            if (retryAfter) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return Task.FromResult(response);
        }
    }

    private static (WebApplicationFactory<Program> Host, MarketProxyService Market, MemoryCache Cache) Start(
        WebApplicationFactory<Program> factory, Provider provider)
    {
        var host = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
        {
            services.AddHttpClient("MarketUpstream").ConfigurePrimaryHttpMessageHandler(() => provider);
            services.AddHttpClient(BrapiClient.Upstream).ConfigurePrimaryHttpMessageHandler(() => provider);
        }));
        var cache = new MemoryCache(new MemoryCacheOptions());
        return (host, new MarketProxyService(host.Services.GetRequiredService<IHttpClientFactory>(), cache,
            brapiToken: () => "test-key", sources: new(() => "yahoo")), cache);
    }

    [Fact]
    public async Task ALongRetryAfterReachesTheCodeAndPausesTheProvider()
    {
        using var provider = new Provider(HttpStatusCode.TooManyRequests, retryAfter: true);
        var (host, market, cache) = Start(factory, provider);
        using var _ = host;
        using var __ = cache;

        await market.GetCorporateEventsAsync("TEST3", "1y", CancellationToken.None);

        Assert.Equal(1, provider.Asked);
        Assert.True(market.BrapiPaused(true));
        await market.GetCorporateEventsAsync("TEST4", "1y", CancellationToken.None);
        Assert.Equal(1, provider.Asked);
    }

    [Fact]
    public async Task AnOutageOfTheProviderIsNotRepeatedWithTheKey()
    {
        using var provider = new Provider(HttpStatusCode.ServiceUnavailable, retryAfter: false);
        var (host, market, cache) = Start(factory, provider);
        using var _ = host;
        using var __ = cache;

        await market.GetCorporateEventsAsync("TEST3", "1y", CancellationToken.None);

        Assert.Equal(1, provider.Asked);
        Assert.False(market.BrapiPaused(true));
    }
}
