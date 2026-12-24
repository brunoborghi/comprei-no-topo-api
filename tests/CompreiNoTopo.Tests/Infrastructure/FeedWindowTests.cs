using System.Text.Json;
using CompreiNoTopo.Application;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class FeedWindowTests
{
    sealed class Fixture : HttpMessageHandler, IHttpClientFactory
    {
        public bool Offline;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Offline) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            var body = request.RequestUri!.Host.Contains("google") ? "<rss><channel><language>pt-BR</language><item><title>PETR4 divulga balanço</title></item></channel></rss>" :
                """{"news":[{"title":"Resultado","link":"https://example.org/a?utm_source=x"},{"title":"Resultado","link":"https://example.org/a#b"},{"title":"Outra","link":"javascript:foo"}]}""";
            return Task.FromResult(new HttpResponseMessage() { Content = new StringContent(body) });
        }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(34)]
    [InlineData(35)]
    [InlineData(36)]
    public async Task PublicQueriesAreDeduplicatedBeforePaging(int count)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new Fixture();
        var service = new NewsAndLogoService(http, cache);
        var window = new FeedWindow(Enumerable.Range(0, count).Select(i => "SYM" + i));
        var (rows, _) = await service.GetNewsAsync(window, default);
        Assert.Equal(count, window.Accepted.Length);
        Assert.Equal(count + 4, window.Success.Count);
        Assert.Equal(3, rows.Count);
        Assert.Single(rows, n => n.Link == "https://example.org/a");
        var missing = rows.Single(n => n.Source == "rss");
        Assert.Null(missing.PublishedAt);
        Assert.Null(missing.Link);
        Assert.Equal("pt-BR", missing.Language);
        Assert.NotEqual(default, missing.CollectedAt);
        Assert.Empty(MarketFeedPaging.Slice(rows, 1, 2).Intersect(MarketFeedPaging.Slice(rows, 2, 2)));
        Assert.Empty(MarketFeedPaging.Slice(rows, int.MaxValue, 100));
        var first = await service.GetNewsAsync(new FeedWindow(["PETR4"]), default);
        var second = await service.GetNewsAsync(new FeedWindow([]), default);
        Assert.Equal("Carteira", first.Items.Single(n => n.Source == "rss").Category);
        Assert.NotEqual("Carteira", second.Items.Single(n => n.Source == "rss").Category);
        Assert.True(second.Cached);
    }

    [Fact]
    public async Task TotalFailureIsNotAnEmptySuccessAndRetryWorks()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new Fixture() { Offline = true };
        var service = new NewsAndLogoService(http, cache);
        var window = new FeedWindow([]);
        await service.GetNewsAsync(window, default);
        Assert.Equal("unavailable", JsonSerializer.SerializeToElement(window.Coverage()).GetProperty("status").GetString());
        var calendar = new MarketCalendarService(null!, null!, http, cache);
        var response = await calendar.GetCalendarAsync(null, null, null, null, 1, 20, default, true);
        Assert.Equal("unavailable", JsonSerializer.SerializeToElement(response).GetProperty("coverage").GetProperty("status").GetString());
        http.Offline = false;
        Assert.NotEmpty((await service.GetNewsAsync(new FeedWindow([]), default)).Items);
    }

    [Fact]
    public void MissingDateAndRevisionPreserveIdentity()
    {
        var entry = new ServerCorporateEvent("id", "TEST3", "Dividend", "", null, 1, null, null, null, "BRL", "b3", "Teste", "public", "2");
        var e = MarketCalendarService.Corporate(entry);
        var day = new DateOnly(2026, 12, 1);
        Assert.Null(e.EventDate);
        Assert.Null(e.ExDate);
        Assert.Null(e.RecordDate);
        Assert.Null(e.PaymentDate);
        Assert.Equal("public:2", e.Id);
        Assert.Single(MarketCalendarService.SelectEvents([e, e], day, day, null, true));
        Assert.Empty(MarketCalendarService.SelectEvents([e], day, day, null, false));
        Assert.Empty(MarketCalendarService.SelectEvents([e], day, day, "Fed", true));
        var revised = MarketCalendarService.Corporate(entry with { RecordDate = day, Revision = 2 });
        Assert.Equal(revised, Assert.Single(MarketCalendarService.SelectEvents([e, revised], day, day, null, true)));
        Assert.Null(revised.ExDate);
        var window = new FeedWindow(["TEST3", "TEST3.SA", "!!"]);
        window.Success.Add("rss");
        Assert.Single(window.Accepted);
        Assert.Single(window.Ignored);
        Assert.Equal("partial", JsonSerializer.SerializeToElement(window.Coverage()).GetProperty("status").GetString());
    }
}
