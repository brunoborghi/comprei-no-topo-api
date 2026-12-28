using System.Net;
using System.Text;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Both sources divide a past dividend by the quantity events that came later. Income is the
// quantity held on the day times the amount paid on the day, so the amount has to be the paid one.
public class NominalDividendTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string Day(int daysAgo) => Today.AddDays(-daysAgo).ToString("yyyy-MM-dd");
    private static long Unix(int daysAgo) =>
        new DateTimeOffset(Today.AddDays(-daysAgo).ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero).ToUnixTimeSeconds();

    // A real case: R$ 0.1252 of interest and R$ 0.6240 of dividend, followed by a 3:2 split and bonuses of 10% and 3%.
    private const string Feed = "{{\"chart\":{{\"result\":[{{\"meta\":{{\"currency\":\"BRL\"}},\"events\":{{" +
        "\"dividends\":{{\"a\":{{\"amount\":0.440836,\"date\":{0}}},\"b\":{{\"amount\":0.36,\"date\":{4}}}}}," +
        "\"splits\":{{\"s\":{{\"date\":{1},\"numerator\":3,\"denominator\":2,\"splitRatio\":\"3:2\"}}," +
        "\"t\":{{\"date\":{2},\"numerator\":110,\"denominator\":100,\"splitRatio\":\"110:100\"}}," +
        "\"u\":{{\"date\":{3},\"numerator\":103,\"denominator\":100,\"splitRatio\":\"103:100\"}}}}}}}}]}}}}";

    private static string Provider() => "{\"results\":[{\"dividendsData\":{\"cashDividends\":[" +
        $"{{\"rate\":0.073668726096,\"label\":\"JCP\",\"lastDatePrior\":\"{Day(1001)}T03:00:00.000Z\",\"paymentDate\":\"{Day(990)}T03:00:00.000Z\"}}," +
        $"{{\"rate\":0.367166813769,\"label\":\"DIVIDENDO\",\"lastDatePrior\":\"{Day(1001)}T03:00:00.000Z\",\"paymentDate\":\"{Day(990)}T03:00:00.000Z\"}}," +
        $"{{\"rate\":0.36,\"label\":\"DIVIDENDO\",\"lastDatePrior\":\"{Day(51)}T03:00:00.000Z\",\"paymentDate\":\"{Day(40)}T03:00:00.000Z\"}}]," +
        "\"stockDividends\":[" +
        $"{{\"label\":\"DESDOBRAMENTO\",\"factor\":1.5,\"lastDatePrior\":\"{Day(801)}T03:00:00.000Z\"}}," +
        // Listed once per share class: still one event.
        $"{{\"label\":\"BONIFICACAO\",\"factor\":1.1,\"lastDatePrior\":\"{Day(401)}T03:00:00.000Z\"}}," +
        $"{{\"label\":\"BONIFICACAO\",\"factor\":1.1,\"lastDatePrior\":\"{Day(401)}T03:00:00.000Z\"}}," +
        $"{{\"label\":\"BONIFICACAO\",\"factor\":1.03,\"lastDatePrior\":\"{Day(101)}T03:00:00.000Z\"}}," +
        // A kind that was never checked against paid amounts changes nothing.
        $"{{\"label\":\"CIS RED CAP\",\"factor\":7,\"lastDatePrior\":\"{Day(601)}T03:00:00.000Z\"}}]}}}}]}}";

    private sealed class Sources : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var host = request.RequestUri!.Host;
            var body = host.Contains("yahoo", StringComparison.Ordinal)
                ? string.Format(Feed, Unix(1000), Unix(800), Unix(400), Unix(100), Unix(50))
                : host.Contains("brapi", StringComparison.Ordinal) ? Provider() : null;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task BothSourcesGiveTheAmountPaidOnTheDay()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var market = new MarketProxyService(new StubHttpClientFactory(new Sources()), cache);

        var events = (await market.GetCorporateEventsCoverageAsync(["ITUB4"], CancellationToken.None)).Events["ITUB4"];

        double[] Amounts(string source, string day) => events.Where(e => e.Source == source && e.ExDate == day && e.AmountPerShare != null)
            .Select(e => Math.Round(e.AmountPerShare!.Value, 4)).Order().ToArray();
        Assert.Equal(new[] { 0.1252, 0.624 }, Amounts("brapi", Day(1001)));
        Assert.Equal(new[] { 0.7492 }, Amounts("yahoo", Day(1000)));
        // Nothing came after the last payment: it is already the paid amount.
        Assert.Equal(new[] { 0.36 }, Amounts("brapi", Day(51)));
        Assert.Equal(3, events.Count(e => e.Kind is "split" or "bonus"));
    }

    [Fact]
    public void ADividendDatedOnTheSplitDayIsAlreadyInTheNewQuantity()
    {
        ServerCorporateEvent Cash(int daysAgo, double amount) =>
            new($"c{daysAgo}", "ABCD3", "dividend", Day(daysAgo), null, amount, null, null, null, "BRL", "yahoo", "Provento");
        ServerCorporateEvent[] events =
        [
            Cash(300, 1), Cash(200, 1), Cash(100, 1),
            new("s", "ABCD3", "split", Day(200), Day(200), null, 1, 10, "1:10", "BRL", "yahoo", "Agrupamento")
        ];

        var restated = MarketProxyService.RestateFeedDividends(events);

        // A reverse split makes the old amount smaller, not larger.
        Assert.Equal(new[] { 0.1, 1d, 1d }, restated.Where(e => e.Kind == "dividend").Select(e => e.AmountPerShare!.Value));
        Assert.Equal($"ABCD3_div_{Day(300)}_0.1000", restated[0].Id);
    }
}
