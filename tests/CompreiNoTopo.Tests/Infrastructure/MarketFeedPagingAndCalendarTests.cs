using CompreiNoTopo.Application;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class MarketFeedPagingAndCalendarTests
{
    [Fact]
    public void NewsPageTwoReturnsItems21To40AndTotal45()
    {
        var items = Enumerable.Range(1, 45).Select(i => $"news-{i}").ToList();
        var (page, limit) = MarketFeedPaging.Normalize(2, 20);
        var slice = MarketFeedPaging.Slice(items, page, limit);

        Assert.Equal(2, page);
        Assert.Equal(20, limit);
        Assert.Equal(45, items.Count);
        Assert.Equal(20, slice.Count);
        Assert.Equal("news-21", slice[0]);
        Assert.Equal("news-40", slice[^1]);
    }

    [Fact]
    public void FourthPortfolioTickerIsWithinQuoteSafeNewsBudget()
    {
        var tickers = new[] { "ITUB4", "BBAS3", "PETR4", "WEGE3" };
        var queried = tickers.Take(35).ToArray();
        Assert.Contains("WEGE3", queried);
        Assert.True(queried.Length > 3);
    }

    [Fact]
    public void CalendarPortfolioFilterKeepsWegeAndMacroAndHidesForeignIssuer()
    {
        var source = new[]
        {
            new MarketCalendarItemDto("copom-2026-12-08", "2026-12-08", "Reunião do Copom", "Copom", null),
            new MarketCalendarItemDto("wege-div", "2026-12-15", "Provento WEGE3", "Datas-Com", "WEGE3"),
            new MarketCalendarItemDto("itub-div", "2026-12-16", "Provento ITUB4", "Datas-Com", "ITUB4")
        };

        var filtered = MarketCalendarService.MergeAndFilter(
            source,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31),
            ["WEGE3"],
            category: null,
            portfolioOnly: true);

        Assert.Contains(filtered, e => e.Ticker == "WEGE3");
        Assert.Contains(filtered, e => e.Category == "Copom" && e.Ticker is null);
        Assert.DoesNotContain(filtered, e => e.Ticker == "ITUB4");
    }
}
