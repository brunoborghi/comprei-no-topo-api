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
        public string? Hangs;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Hangs != null && request.RequestUri!.Host.Contains(Hangs)) await Task.Delay(Timeout.Infinite, ct);
            if (Offline) return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
            var body = request.RequestUri!.Host.Contains("google") ? "<rss><channel><language>pt-BR</language><item><title>PETR4 divulga balanço</title></item></channel></rss>" :
                """{"news":[{"title":"Resultado","link":"https://example.org/a?utm_source=x"},{"title":"Resultado","link":"https://example.org/a#b"},{"title":"Outra","link":"javascript:foo"}]}""";
            return new HttpResponseMessage() { Content = new StringContent(body) };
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
    public void FeedBudgetEndsBeforeTheAppGivesUp()
    {
        // O app desiste se a resposta não começar em 8 s.
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new Fixture();
        Assert.InRange(new NewsAndLogoService(http, cache).FeedBudget, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6));
    }

    [Theory]
    [InlineData("google", "partial")]
    [InlineData(".", "unavailable")]
    public async Task HangingSourceDoesNotHoldTheOthers(string hangs, string status)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new Fixture() { Hangs = hangs };
        var service = new NewsAndLogoService(http, cache) { FeedBudget = TimeSpan.FromSeconds(1) };
        // Mais fontes do que consultas simultâneas: a fila também respeita o prazo.
        var window = new FeedWindow(Enumerable.Range(0, 20).Select(i => "SYM" + i));
        var (rows, _) = await service.GetNewsAsync(window, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(status, JsonSerializer.SerializeToElement(window.Coverage()).GetProperty("status").GetString());
        Assert.Equal(status == "partial" ? 2 : 24, window.Failed.Count);
        Assert.Equal(status == "partial", rows.Any(n => n.Source == "yahoo"));

        http.Hangs = null;
        var again = await service.GetNewsAsync(new FeedWindow([]), default);
        Assert.Contains(again.Items, n => n.Source == "rss");
    }

    [Fact]
    public async Task CallerCancellationIsNotAPartialFeed()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new Fixture() { Hangs = "google" };
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NewsAndLogoService(http, cache).GetNewsAsync(new FeedWindow([]), caller.Token));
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

    [Theory]
    [InlineData("Dividend", "Dividendo")]
    [InlineData("Dividendo", "Dividendo")]
    [InlineData("DIVIDENDO", "Dividendo")]
    [InlineData("dividends", "Dividendos")]
    [InlineData("Dividendos", "Dividendos")]
    [InlineData("RENDIMENTO", "Rendimento")]
    [InlineData("RENDIMENTO FII (CVM)", "Rendimento FII (CVM)")]
    [InlineData("Rendimento FII (CVM)", "Rendimento FII (CVM)")]
    [InlineData("AMORTIZACAO", "Amortização")]
    [InlineData("AMORTIZAÇÃO RF", "Amortização RF")]
    [InlineData("JCP", "JCP")]
    [InlineData("", "Dividendo TEST11")]
    public void TheTitleOfAnIncomeEventIsInPortuguese(string label, string title)
    {
        var entry = new ServerCorporateEvent("id", "TEST11", "Dividend", "", null, 1, null, null, null, "BRL", "brapi", label);
        Assert.Equal(title, MarketCalendarService.Corporate(entry).Title);
    }
}
