using System.Net;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class OperationalHttpTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private sealed class LogoTransport(string mediaType, bool active = true) : HttpMessageHandler
    {
        public List<Uri> Destinations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Destinations.Add(request.RequestUri!);
            var shape = active ? "<script>alert(1)</script>" : "<circle cx='20' cy='20' r='10'/>";
            var svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='50' height='50'>{shape}</svg>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(svg, System.Text.Encoding.UTF8, mediaType),
                RequestMessage = request
            });
        }
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/png")]
    [InlineData("image/jpeg")]
    [InlineData("image/webp")]
    public async Task LogoProxyRejectsActiveSvgEvenWithWrongContentTypeAndCachesTheMiss(string mediaType)
    {
        using var transport = new LogoTransport(mediaType);
        using var host = WithTransport("LogoUpstream", transport);
        var service = host.Services.GetRequiredService<NewsAndLogoService>();
        Assert.Null((await service.GetLogoAsync("TEST3.SA", default)).Body);
        Assert.Equal(2, transport.Destinations.Count);
        Assert.All(transport.Destinations, uri => Assert.True(LogoPolicy.Allowed(uri)));
        Assert.Null((await service.GetLogoAsync("TEST3", default)).Body);
        Assert.Equal(2, transport.Destinations.Count);
    }

    [Fact]
    public async Task LogoProxyCachesOnlySanitizedArtwork()
    {
        using var transport = new LogoTransport("image/svg+xml", active: false);
        using var host = WithTransport("LogoUpstream", transport);
        var service = host.Services.GetRequiredService<NewsAndLogoService>();
        var result = await service.GetLogoAsync("TEST3", default);
        Assert.NotNull(result.Body);
        Assert.Contains("viewBox=\"0 0 50 50\"", System.Text.Encoding.UTF8.GetString(result.Body));
        Assert.Equal(result, await service.GetLogoAsync("test3.sa", default));
        Assert.Single(transport.Destinations);
    }

    private sealed class Transport(bool stall = false) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            if (stall) await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
        }
    }

    private WebApplicationFactory<Program> WithTransport(string name, HttpMessageHandler handler) =>
        factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => handler)));

    [Theory]
    [InlineData("OfficialDisclosures", 45)]
    [InlineData("MarketPages", 6)]
    [InlineData("Fundamentus", 15)]
    [InlineData(nameof(IAccountStatus), 5)]
    [InlineData("B3InvestorFlow", 15)]
    [InlineData("MarketUpstream", 8)]
    [InlineData("B3OfficialUpstream", 300)]
    [InlineData("DadosDeMercadoUpstream", 6)]
    [InlineData("BcbCalendarUpstream", 8)]
    [InlineData("FedCalendarUpstream", 8)]
    [InlineData("LogoUpstream", 4)]
    [InlineData("GeminiUpstream", 30)]
    public async Task EachClientHasFiniteTimeoutAndOnlyOneRetryOnTransientGet(string name, int seconds)
    {
        using var transport = new Transport();
        using var host = WithTransport(name, transport);
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var response = await client.GetAsync("https://provider.example/");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(2, transport.Attempts);
        Assert.Equal(TimeSpan.FromSeconds(seconds), client.Timeout);
        if (name == "LogoUpstream") Assert.Equal(256 * 1024, client.MaxResponseContentBufferSize);
    }

    [Theory]
    [InlineData(nameof(IAccountStatus), "POST")]
    [InlineData("GeminiUpstream", "POST")]
    [InlineData("MarketUpstream", "PATCH")]
    [InlineData("MarketUpstream", "PUT")]
    [InlineData("MarketUpstream", "DELETE")]
    [InlineData("MarketUpstream", "CUSTOM")]
    public async Task UnsafeOrUnknownMethodIsNotRetried(string name, string method)
    {
        using var transport = new Transport();
        using var host = WithTransport(name, transport);
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://provider.example/");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, transport.Attempts);
    }

    [Fact]
    public async Task StalledRequestIsCancelledAndBoundedAcrossBothAttempts()
    {
        using var transport = new Transport(stall: true);
        using var host = WithTransport("LogoUpstream", transport);
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("LogoUpstream");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(() => client.GetAsync("https://provider.example/", guard.Token));
        Assert.True(error is TaskCanceledException or Polly.Timeout.TimeoutRejectedException, error?.ToString());
        Assert.False(guard.IsCancellationRequested);
        Assert.Equal(2, transport.Attempts);
    }
}
