using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class MarketAuthHttpTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public MarketAuthHttpTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task CalendarAndNewsReturn401WithoutBearer()
    {
        var client = _factory.CreateClient();

        var calendar = await client.GetAsync("/api/market/calendar");
        var news = await client.GetAsync("/api/market/news");

        Assert.Equal(HttpStatusCode.Unauthorized, calendar.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, news.StatusCode);
    }
}
