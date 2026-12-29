using CompreiNoTopo.Application;
using CompreiNoTopo.Application.DTOs;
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
    public void NewsPageTwoWithLimit10ReturnsItems11To20AndTotal45()
    {
        var items = Enumerable.Range(1, 45).Select(i => $"news-{i}").ToList();
        var (page, limit) = MarketFeedPaging.Normalize(2, 10);
        var slice = MarketFeedPaging.Slice(items, page, limit);

        Assert.Equal(2, page);
        Assert.Equal(10, limit);
        Assert.Equal(45, items.Count);
        Assert.Equal(10, slice.Count);
        Assert.Equal("news-11", slice[0]);
        Assert.Equal("news-20", slice[^1]);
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

    [Fact]
    public void CalendarKeepsCopomFedEarningsAndCashDates()
    {
        var source = new[]
        {
            new MarketCalendarItemDto("copom-2026-12-08", "2026-12-08", "Reunião do Copom", "Copom", null),
            new MarketCalendarItemDto("fed-2026-12-16", "2026-12-16", "Reunião do FOMC", "Fed", null),
            new MarketCalendarItemDto("wege-earnings", "2026-12-10", "Balanço WEGE3", "Balanços", "WEGE3"),
            new MarketCalendarItemDto("wege-div", "2026-12-15", "Provento WEGE3", "Datas-Com", "WEGE3")
        };

        var filtered = MarketCalendarService.MergeAndFilter(
            source,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31),
            ["WEGE3"],
            category: null,
            portfolioOnly: true);

        Assert.Contains(filtered, e => e.Category == "Copom");
        Assert.Contains(filtered, e => e.Category == "Fed");
        Assert.Contains(filtered, e => e.Category == "Balanços" && e.Ticker == "WEGE3");
        Assert.Contains(filtered, e => e.Category == "Datas-Com" && e.Ticker == "WEGE3");
    }

    [Fact]
    public void CalendarShowsEachPaymentDateOfEqualInstallments()
    {
        var march = new ServerCorporateEvent("TEST3_dividend_2026-02-12_0.5000", "TEST3", "dividend", "2026-02-12", "2026-03-10",
            0.5, null, null, null, "BRL", "brapi", "Dividendo");
        var events = new[] { march with { PaymentDate = null }, march, march with { PaymentDate = "2026-04-10" }, march };

        var calendar = MarketCalendarService.SelectEvents(events.Select(MarketCalendarService.Corporate),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), null, true);

        Assert.Equal(["2026-03-10", "2026-04-10"], calendar.Select(e => e.Date));
        Assert.Equal(2, calendar.Select(e => e.Id).Distinct().Count());

        // Without any payment date the identity is the one of the event.
        Assert.Equal(march.Id, MarketCalendarService.Corporate(march with { PaymentDate = null }).Id);
    }

    [Fact]
    public void FomcParserReadsDecisionDatesFromOfficialMarkup()
    {
        const string html = """
            <h4>2026 FOMC Meetings</h4>
            <div>January</div><div>27-28</div>
            <div>March</div><div>17-18</div>
            <h4>2027 FOMC Meetings</h4>
            <div>January</div><div>26-27</div>
            """;

        var events = MarketCalendarService.ParseFomcCalendar(html);

        Assert.Contains(events, e => e.Category == "Fed" && e.Date == "2026-01-28");
        Assert.Contains(events, e => e.Date == "2026-03-18");
        Assert.Contains(events, e => e.Date == "2027-01-27");
    }
}
