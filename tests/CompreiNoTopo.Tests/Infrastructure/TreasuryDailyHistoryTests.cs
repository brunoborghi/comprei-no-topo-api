using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class TreasuryDailyHistoryTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private sealed class Source(string? csv) : HttpMessageHandler, IHttpClientFactory
    {
        public int Downloads;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.Host.Contains("tesourotransparente")) throw new HttpRequestException();
            Interlocked.Increment(ref Downloads);
            return csv is null ? throw new HttpRequestException() : Task.FromResult(new HttpResponseMessage { Content = new StringContent(csv) });
        }
    }

    private static string Row(string type, string maturity, int daysAgo, string sell) =>
        $"{type};{maturity};{Today.AddDays(-daysAgo):dd/MM/yyyy};7,0;7,1;1500,00;{sell};1399,00\n";

    private static string Csv(params string[] rows) =>
        "Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha\n" + string.Concat(rows);

    private static readonly string File = Csv(
        Row("Tesouro IPCA+", "15/05/2045", 500, "1.300,00"), Row("Tesouro IPCA+", "15/05/2045", 4, "1.400,10"),
        Row("Tesouro IPCA+", "15/05/2045", 3, "1.401,20"), Row("Tesouro IPCA+", "15/05/2045", 2, "0,00"),
        Row("Tesouro Prefixado", "01/01/2032", 3, "700,00"), Row("Tesouro Prefixado", "01/07/2032", 3, "680,00"),
        Row("Tesouro Prefixado com Juros Semestrais", "01/01/2032", 3, "900,00"));

    /// Each call is a new process: only the repository is shared.
    private static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> Read(Source source, InMemorySharedMarketRepository repo)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        return await new TreasuryPriceService(source, cache, null!, repo).GetDailyTreasuryPuAsync(default);
    }

    [Fact]
    public async Task EachDayHasItsRedemptionPriceUnderEveryTickerOfTheBond()
    {
        var daily = await Read(new Source(File), new());
        // A bond without coupons keeps its whole history. The day without a price is absent, never zero.
        Assert.Equal(new Dictionary<DateOnly, double> { [Today.AddDays(-500)] = 1300, [Today.AddDays(-4)] = 1400.1, [Today.AddDays(-3)] = 1401.2 }, daily["TESOURO-IPCA45"]);
        Assert.Equal(daily["TESOURO-IPCA45"], daily["TESOURO-IPCA-2045"]);
        Assert.Equal(900, Assert.Single(daily["TESOURO-PREJS32"]).Value);
    }

    [Fact]
    public async Task ATickerSharedByTwoMaturitiesIsNotPriced()
    {
        var daily = await Read(new Source(File), new());
        Assert.DoesNotContain(daily.Keys, k => k.StartsWith("TESOURO-PRE", StringComparison.Ordinal) && !k.Contains("JS"));

        // Also when the other maturity has no recent price: the ticker still does not say which one is held.
        var matured = await Read(new Source(Csv(Row("Tesouro Prefixado", "01/01/2032", 3, "700,00"), Row("Tesouro Prefixado", "01/07/2032", 900, "500,00"))), new());
        Assert.Empty(matured);
    }

    [Fact]
    public async Task AWarmSnapshotServesTheHistoryWithoutTheDownload()
    {
        var repo = new InMemorySharedMarketRepository();
        var first = await Read(new Source(File), repo);
        repo.Snapshot = repo.LastWrite;

        var offline = new Source(null);
        var warm = await Read(offline, repo);
        Assert.Equal(0, offline.Downloads);
        Assert.Equal(first.Keys.Order(), warm.Keys.Order());
        Assert.Equal(first["TESOURO-IPCA45"], warm["TESOURO-IPCA45"]);

        // Older than the usual interval and with the file down: the dated prices still serve.
        repo.Snapshot = repo.LastWrite! with { UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2).ToString("O") };
        Assert.Equal(first["TESOURO-IPCA45"], (await Read(offline, repo))["TESOURO-IPCA45"]);
        Assert.Equal(1, offline.Downloads);
    }

    [Fact]
    public async Task AWarmSnapshotFromBeforeTheHistoryIsReadWithoutTheDownload()
    {
        var repo = new InMemorySharedMarketRepository
        {
            Snapshot = new("treasury", "tesouro_transparente_ckan", new()
            {
                ["basis"] = "redemption.v1",
                ["unitPrices"] = new Dictionary<string, object> { ["TESOURO-IPCA45"] = 1300.5 }
            }, 1, "system", DateTimeOffset.UtcNow.AddHours(-1).ToString("O"))
        };
        var source = new Source(File);
        Assert.Empty(await Read(source, repo));
        Assert.Equal(0, source.Downloads);
    }

    [Fact]
    public async Task ABondHasItsWholeHistoryAndOneWithCouponsOnlyTheLastYear()
    {
        var repo = new InMemorySharedMarketRepository();
        var file = Csv(Row("Tesouro IPCA+", "15/05/2045", 2500, "900,00"), Row("Tesouro IPCA+", "15/05/2045", 3, "1.401,20"),
            Row("Tesouro Selic", "01/03/2031", 500, "14.000,00"), Row("Tesouro Selic", "01/03/2031", 4, "17.000,00"),
            Row("Tesouro IPCA+ com Juros Semestrais", "15/05/2055", 500, "4.000,00"), Row("Tesouro IPCA+ com Juros Semestrais", "15/05/2055", 3, "4.100,00"),
            Row("Tesouro Selic", "01/03/2025", 700, "15.000,00")); // no price in the last year: matured
        void Check(IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>> daily)
        {
            Assert.Equal(new Dictionary<DateOnly, double> { [Today.AddDays(-2500)] = 900, [Today.AddDays(-3)] = 1401.2 }, daily["TESOURO-IPCA45"]);
            Assert.Equal(new Dictionary<DateOnly, double> { [Today.AddDays(-500)] = 14000, [Today.AddDays(-4)] = 17000 }, daily["TESOURO-SELIC31"]);
            Assert.Equal(new Dictionary<DateOnly, double> { [Today.AddDays(-3)] = 4100 }, daily["TESOURO-IPCAJS55"]);
            Assert.DoesNotContain("TESOURO-SELIC25", daily.Keys);
        }
        Check(await Read(new Source(file), repo));
        repo.Snapshot = repo.LastWrite;
        Check(await Read(new Source(null), repo));
    }

    [Fact]
    public async Task ASnapshotWithOnePriceForEveryDayIsStillRead()
    {
        var repo = new InMemorySharedMarketRepository
        {
            Snapshot = new("treasury", "tesouro_transparente_ckan", new()
            {
                ["basis"] = "redemption.v1",
                ["unitPrices"] = new Dictionary<string, object> { ["TESOURO-IPCA45"] = 1300.5 },
                ["dailyPu"] = """{"Days":["2026-01-05","2026-01-06"],"Bonds":{"Tesouro IPCA\u002B 15/05/2045":[null,1300.5]}}"""
            }, 1, "system", DateTimeOffset.UtcNow.AddHours(-1).ToString("O"))
        };
        Assert.Equal(new Dictionary<DateOnly, double> { [new(2026, 1, 6)] = 1300.5 }, (await Read(new Source(null), repo))["TESOURO-IPCA45"]);
    }

    [Theory]
    [InlineData("BTC-USD", "range=5y")]
    [InlineData("AAPL", "range=1y")]
    public async Task OnlyACoinAsksForTheLongDailyHistory(string symbol, string range)
    {
        var feed = new Feed();
        await new MarketProxyService(feed, new MemoryCache(new MemoryCacheOptions())).GetDailyHistoryAsync(symbol, default);
        Assert.NotEmpty(feed.Urls);
        Assert.All(feed.Urls, u => Assert.Contains(range, u));
        Assert.All(feed.Urls, u => Assert.Contains("interval=1d", u));
    }

    private sealed class Feed : HttpMessageHandler, IHttpClientFactory
    {
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Urls = [];
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
