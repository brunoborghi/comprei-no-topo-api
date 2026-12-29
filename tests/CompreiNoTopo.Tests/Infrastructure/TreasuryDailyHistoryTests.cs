using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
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

    private static readonly string[] Held = ["TESOURO-IPCA45", "TESOURO-IPCA-2045", "TESOURO-PRE32", "TESOURO-PRE-2032", "TESOURO-PREJS32",
        "TESOURO-SELIC31", "TESOURO-SELIC25", "TESOURO-IPCAJS55"];

    /// Each call is a new process: only the repository is shared.
    private static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> Read(
        Source source, InMemorySharedMarketRepository repo, params string[] tickers)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        return await new TreasuryPriceService(source, cache, null!, repo).GetDailyTreasuryPuAsync(tickers.Length > 0 ? tickers : Held, default);
    }

    private static SharedMarketSnapshot Saved(TimeSpan age, string? dailyPu = null)
    {
        var summary = new Dictionary<string, object?>
        {
            ["basis"] = "redemption.v1",
            ["unitPrices"] = new Dictionary<string, object> { ["TESOURO-IPCA45"] = 1300.5 }
        };
        if (dailyPu != null) summary["dailyPu"] = dailyPu;
        return new("treasury", "tesouro_transparente_ckan", summary, 1, "system", (DateTimeOffset.UtcNow - age).ToString("O"));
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
    public async Task AWarmSnapshotFromBeforeTheHistoryWaitsForItsNextRefresh()
    {
        var repo = new InMemorySharedMarketRepository { Snapshot = Saved(TimeSpan.FromHours(1)) };
        var source = new Source(File);
        Assert.Empty(await Read(source, repo));
        Assert.Equal(0, source.Downloads);
        Assert.Empty(repo.DailyWrites);

        repo.Snapshot = Saved(TimeSpan.FromHours(13));
        Assert.Equal(3, (await Read(source, repo))["TESOURO-IPCA45"].Count);
        Assert.Equal(1, source.Downloads);
        Assert.Equal(["TESOURO-IPCA45", "TESOURO-PREJS32"], Assert.Single(repo.DailyWrites));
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
    public async Task ASnapshotWithTheOldTextIsIgnoredAndNotWrittenAgain()
    {
        const string old = """{"Days":["2026-01-05","2026-01-06"],"Bonds":{"Tesouro IPCA\u002B 15/05/2045":[null,1300.5]}}""";
        var repo = new InMemorySharedMarketRepository { Snapshot = Saved(TimeSpan.FromHours(1), old) };
        Assert.Empty(await Read(new Source(null), repo));

        repo.Snapshot = Saved(TimeSpan.FromHours(13), old);
        await Read(new Source(File), repo);
        Assert.Equal(["basis", "unitPrices"], repo.LastWrite!.Summary.Keys.Order());
    }

    [Fact]
    public async Task EachBondIsOneDocumentWithTheReservedFieldsAndANativeMap()
    {
        var repo = new InMemorySharedMarketRepository();
        await Read(new Source(File), repo);
        Assert.Equal(["TESOURO-IPCA45", "TESOURO-PREJS32"], repo.Daily.Keys.Order());

        var payload = FirestoreSharedMarketRepository.DailyClosesPayload(repo.Daily["TESOURO-IPCA45"]);
        Assert.Equal(["closes", "currency", "source", "symbol", "updatedAt"], payload.Keys.Order());
        Assert.Equal(("TESOURO-IPCA45", "BRL", "tesouro_transparente_ckan"), (payload["symbol"], payload["currency"], payload["source"]));
        Assert.Equal(FieldValue.ServerTimestamp, payload["updatedAt"]);
        var closes = Assert.IsType<Dictionary<string, double>>(payload["closes"]);
        Assert.Equal(1400.1, closes[Today.AddDays(-4).ToString("yyyy-MM-dd")]);

        // As the database gives it back.
        payload["closes"] = closes.ToDictionary(c => c.Key, c => (object)c.Value);
        Assert.Equal(repo.Daily["TESOURO-IPCA45"].Closes, FirestoreSharedMarketRepository.ParseDailyCloses("TESOURO-IPCA45", payload)!.Closes);
        payload["closes"] = "{}";
        Assert.Null(FirestoreSharedMarketRepository.ParseDailyCloses("TESOURO-IPCA45", payload));
    }

    [Fact]
    public async Task OnlyTheDocumentsTheFileChangedAreWritten()
    {
        var repo = new InMemorySharedMarketRepository();
        await Read(new Source(File), repo);
        await Read(new Source(File), repo);
        Assert.Single(repo.DailyWrites);

        // The oldest day of a bond with coupons left the window: nothing new to write.
        var coupons = repo.Daily["TESOURO-PREJS32"];
        repo.Daily["TESOURO-PREJS32"] = coupons with { Closes = new Dictionary<DateOnly, double>(coupons.Closes) { [Today.AddDays(-371)] = 880 } };
        await Read(new Source(File), repo);
        Assert.Single(repo.DailyWrites);

        await Read(new Source(File + Row("Tesouro IPCA+", "15/05/2045", 1, "1.402,00")), repo);
        Assert.Equal(["TESOURO-IPCA45"], repo.DailyWrites[^1]);
        // A corrected price and a day taken back are changes too.
        await Read(new Source(File.Replace("1.401,20", "1.401,30")), repo);
        Assert.Equal(3, repo.DailyWrites.Count);
        Assert.Equal(1401.3, repo.Daily["TESOURO-IPCA45"].Closes[Today.AddDays(-3)]);
        Assert.DoesNotContain(Today.AddDays(-1), repo.Daily["TESOURO-IPCA45"].Closes.Keys);
    }

    [Fact]
    public async Task OnlyTheBondsAskedForAreReadAndOnlyOnce()
    {
        var repo = new InMemorySharedMarketRepository();
        await Read(new Source(File), repo);
        repo.Snapshot = Saved(TimeSpan.FromHours(1));
        repo.DailyReads.Clear();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new TreasuryPriceService(new Source(null), cache, null!, repo);
        Assert.Empty(await service.GetDailyTreasuryPuAsync([], default));
        Assert.Empty(await service.GetDailyTreasuryPuAsync(["TESOURO-IPCA", "PETR4", ""], default));
        Assert.Empty(repo.DailyReads);

        var daily = await service.GetDailyTreasuryPuAsync(["TESOURO-IPCA-2045", "TESOURO-IPCA45"], default);
        Assert.Equal(["TESOURO-IPCA45"], Assert.Single(repo.DailyReads));
        Assert.Equal(["TESOURO-IPCA-2045", "TESOURO-IPCA45"], daily.Keys.Order(StringComparer.Ordinal));
        await service.GetDailyTreasuryPuAsync(["TESOURO-IPCA45"], default);
        Assert.Single(repo.DailyReads);

        // Without a document there is no price, and it is asked for again.
        Assert.Empty(await service.GetDailyTreasuryPuAsync(["TESOURO-SELIC31"], default));
        repo.Daily["TESOURO-SELIC31"] = new("TESOURO-SELIC31", "BRL", "x", new Dictionary<DateOnly, double> { [Today] = 17000 });
        Assert.Equal(17000, (await service.GetDailyTreasuryPuAsync(["TESOURO-SELIC31"], default))["TESOURO-SELIC31"][Today]);
    }

    [Fact]
    public async Task AReconcileAsksOnlyForTheTreasuryBondsOfTheLedger()
    {
        var market = new InMemorySharedMarketRepository { Snapshot = Saved(TimeSpan.FromHours(1)) };
        var book = new Application.PortfolioUseCasesTests.FakePortfolioRepository();
        PortfolioTransaction Buy(string ticker, string assetClass) =>
            new(ticker, "u", "2026-01-06", "Negocia\u00e7\u00e3o", "Compra", ticker, assetClass, 1, 1000, 1000, 0, "Confirmado", "");
        book.Transactions.AddRange([Buy("TESOURO-IPCA-2045", "Tesouro Direto"), Buy("PETR4", "A\u00e7\u00f5es BR"), Buy("CDB-A", "Renda Fixa")]);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var source = new Source(null);
        await new ReconcilePortfolioUseCase(book, book, book, new TreasuryPriceService(source, cache, null!, market)).ExecuteAsync("u", default);
        Assert.Equal(["TESOURO-IPCA45"], Assert.Single(market.DailyReads));
        Assert.Equal(0, source.Downloads);
    }

    [Fact]
    public async Task ASecondMaturityWithdrawsThePricesSavedForTheFirst()
    {
        var repo = new InMemorySharedMarketRepository();
        var first = Row("Tesouro Prefixado", "01/01/2032", 3, "700,00");
        Assert.NotEmpty(await Read(new Source(Csv(first)), repo, "TESOURO-PRE32"));

        var both = Csv(first, Row("Tesouro Prefixado", "01/07/2032", 2, "680,00"));
        Assert.Empty(await Read(new Source(both), repo, "TESOURO-PRE32"));
        repo.Snapshot = Saved(TimeSpan.FromHours(1));
        Assert.Empty(await Read(new Source(null), repo, "TESOURO-PRE32"));
        await Read(new Source(both), repo);
        Assert.Equal(2, repo.DailyWrites.Count);
    }

    [Theory]
    [InlineData("Tesouro IPCA+ 15/05/2045", "TESOURO-IPCA45")]
    [InlineData("Tesouro IPCA+ com Juros Semestrais 15/05/2055", "TESOURO-IPCAJS55")]
    [InlineData("Tesouro Selic 01/03/2031", "TESOURO-SELIC31")]
    [InlineData("Tesouro Prefixado 01/01/2032", "TESOURO-PRE32")]
    [InlineData("Tesouro Prefixado com Juros Semestrais 01/01/2035", "TESOURO-PREJS35")]
    [InlineData("Tesouro Renda+ Aposentadoria Extra 15/12/2049", "TESOURO-RENDA49")]
    [InlineData("Tesouro Educa+ 15/12/2030", "TESOURO-EDUCA30")]
    public void EveryTickerOfABondFindsItsDocument(string bond, string symbol) =>
        Assert.All(TreasuryPriceService.BuildTickerAliases(bond), alias => Assert.Equal(symbol, TreasuryPriceService.DailySymbol(alias)));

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
