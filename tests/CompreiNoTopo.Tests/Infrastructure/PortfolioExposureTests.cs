using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A synthetic portfolio crossed with what funds hold: synthetic ones, and the public test funds as the provider answered with the key.
// The two recordings of WRLD11 keep only some of the 500 rows of each page, whole and in order, with the count of the pages as it was.
public sealed class PortfolioExposureTests : IDisposable
{
    private const string Owner = "synthetic-owner";
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly InMemorySharedMarketRepository _store = new();
    private readonly Clock _clock = new();
    private readonly Provider _provider = new();

    public void Dispose() => _cache.Dispose();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Sent(string Method, string Url, string Headers, bool HasBody);

    /// Answers by fund and page, and keeps everything that left.
    private sealed class Provider : HttpMessageHandler
    {
        private readonly List<Sent> _sent = [];
        public Dictionary<string, object[]> Pages { get; } = [];
        public Dictionary<string, Func<int, string>> Whole { get; } = [];
        public HttpStatusCode? Refusal { get; set; }
        public string? RefusedPage { get; set; }
        public Sent[] All { get { lock (_sent) return [.. _sent]; } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_sent) _sent.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri,
                string.Join('\n', request.Headers.Select(h => $"{h.Key}: {string.Join(',', h.Value)}")), request.Content is not null));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (Refusal is { } status && (RefusedPage is null || RefusedPage == query["page"])) return Task.FromResult(new HttpResponseMessage(status));
            if (Whole.TryGetValue(query["symbols"].ToString(), out var whole))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(whole(int.Parse(query["page"].ToString())), Encoding.UTF8, "application/json") });
            if (!Pages.TryGetValue(query["symbols"].ToString(), out var pages)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var body = JsonSerializer.Serialize(new { funds = new[] { pages[int.Parse(query["page"].ToString()) - 1] } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static object Row(double? weight, string? symbol, string? assetClass = "equity", string? country = "BR", string? sector = null,
        string? name = null, string? node = null) =>
        new { symbol, name = name ?? symbol, assetClass, country, sector, weightPercent = weight, node = node is null ? null : new { kind = node } };

    private string Recent => _clock.Now.AddDays(-60).ToString("yyyy-MM-dd");

    private void Fund(string symbol, params object[] rows) => FundPages(symbol, Recent, rows);

    private void FundPages(string symbol, string? date, params object[][] pages) =>
        _provider.Pages[symbol] = [.. pages.Select((rows, i) => (object)new
        {
            symbol,
            referenceDate = date,
            summary = new { countries = new[] { new { country = "DE", countryName = "Alemanha" } } },
            holdings = rows,
            pagination = new { page = i + 1, limit = 500, totalItems = rows.Length, totalPages = pages.Length, hasNextPage = i + 1 < pages.Length }
        })];

    private static PortfolioAsset Asset(string ticker, string assetClass, double balance, string currency = "BRL", double quantity = 7) =>
        new(ticker, Owner, ticker, "Teste " + ticker, assetClass, "Outros", currency, quantity, 1, 1, 1, balance, balance);

    /// One position a page, so that every reading goes through the pagination.
    private sealed class Book(params PortfolioAsset[] assets) : IPortfolioOverview
    {
        public static readonly DateTimeOffset Published = new(2026, 12, 30, 1, 30, 0, TimeSpan.Zero);
        public bool Moved { get; init; }
        private readonly PortfolioAsset[] _assets = [.. assets.OrderBy(a => a.Id, StringComparer.Ordinal)];
        public Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct) => Task.FromResult(
            new PortfolioSummaryView(owner, 3, 0, 1, _assets.Length, _assets.Sum(a => a.BalanceBrl), 0, 0, 0, Published));
        public Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct)
        {
            if (Moved) throw new PortfolioConflictException("changed");
            var rest = _assets.Where(a => after is null || string.CompareOrdinal(a.Id, after) > 0).ToArray();
            var items = rest.Take(size).Select(a => a with { OwnerId = owner }).ToArray();
            return Task.FromResult(new PortfolioPositionPage(owner, revision, _assets.Length, items, rest.Length > size ? items[^1].Id : null));
        }
        public Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
        public Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Listed(Dictionary<string, string>? kinds = null, Dictionary<string, string>? sectors = null) : IListedFundKindReader, IListedSectorReader
    {
        public Task<string?> ReadKindAsync(string ticker, CancellationToken ct) => Task.FromResult(kinds?.GetValueOrDefault(ticker));
        public Task<string?> ReadSectorAsync(string? symbol, string? sourceSector, CancellationToken ct) =>
            Task.FromResult(symbol is not null && sectors?.GetValueOrDefault(symbol) is { } sector ? sector : sourceSector);
    }

    private BrapiHoldingsReader Reader(MemoryCache? cache = null, string? key = "test-key") =>
        new(new BrapiClient(new StubHttpClientFactory(_provider), new(_cache, _store), () => key), cache ?? _cache, _store, clock: _clock);

    private async Task<ExposureReading> Read(Book book, Listed? listed = null, BrapiHoldingsReader? reader = null, string owner = Owner)
    {
        listed ??= new();
        var answer = await new PortfolioExposure(new QueryPortfolioOverview(book), reader ?? Reader(), listed, listed, _clock).ExecuteAsync(owner, default);
        Assert.Null(answer.Reason);
        // What is shown by sector and by country is what is covered, no more and no less.
        Assert.Equal(answer.Value!.CoveragePct ?? 0, answer.Value.Sectors.Sum(s => s.WeightPct), 2);
        Assert.Equal(answer.Value.CoveragePct ?? 0, answer.Value.Countries.Sum(s => s.WeightPct), 2);
        return answer.Value;
    }

    private static string Recorded(string name, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", name + ".json"));

    private void Record(string symbol) => _provider.Whole[symbol] = _ => Recorded("funds-holdings." + symbol);

    /// The first page and the twentieth are the recorded ones. The twentieth, all of it below the names kept, stands for the others.
    private void RecordTheGlobalFund() => _provider.Whole["WRLD11"] = page => Recorded(page == 1 ? "funds-holdings.WRLD11" : "funds-holdings.WRLD11.last");

    [Fact]
    public async Task TheRecordedFundOfSharesOpensWhole()
    {
        Record("BOVA11");
        var composition = (await Reader().ReadAsync("BOVA11", default))!;
        Assert.Equal(("BOVA11", "2026-11-30", 82), (composition.Symbol, composition.ReferenceDate, composition.Holdings.Count));
        Assert.Equal(new FundHolding("ITUB4", "ITAUUNIBANCO", "equity", "Brasil", "Finance", 9.2468), composition.Holdings[0]);
        // The percentages are of the fund, from 0 to 100, and the debts are negative.
        Assert.Equal(99.9998, composition.Holdings.Sum(h => h.WeightPct), 4);
        Assert.Equal(-2.5188, composition.Holdings.Single(h => h.AssetClass == "payable").WeightPct);
        // A fund the source did not open, a future and the cash have a name and no code.
        Assert.Equal(["cash", "derivative", "fund", "payable", "receivable", "repo"], composition.Holdings.Where(h => h.Symbol is null).Select(h => h.AssetClass).Order());

        var reading = await Read(new(Asset("ITUB4", "Ações BR", 100), Asset("BOVA11", "ETFs", 100)));
        Assert.Empty(reading.Reasons);
        Assert.True(reading.Companies[0] is { Symbol: "ITUB4", DirectPct: 50, IndirectPct: 4.6234 });
        Assert.Equal(99.9205, reading.CoveragePct!.Value, 3);
    }

    [Fact]
    public async Task TheRecordedFundOfRealEstateFundsHasNoCompanies()
    {
        Record("XFIX11");
        var composition = (await Reader().ReadAsync("XFIX11", default))!;
        Assert.Equal(100, composition.Holdings.Sum(h => h.WeightPct), 3);
        // Quotas the source calls shares, with the code only in the name: 44 rows and 31% of the fund.
        Assert.Contains(new FundHolding(null, "Ações - BTLG11", "equity", "Brasil", null, 3.7837), composition.Holdings);
        var funds = composition.Holdings.Select(h => h.Symbol ?? h.Name?[^6..]).OfType<string>().Where(c => c.EndsWith("11", StringComparison.Ordinal)).Distinct();

        var reading = await Read(new(Asset("XFIX11", "ETFs", 100)), new(funds.ToDictionary(c => c, _ => "fii")));
        Assert.Empty(reading.Companies);
        // Three of them weigh so little that the reader kept no name.
        Assert.Equal(["Caixa", "FIIs", "Renda Fixa"], reading.Sectors.Where(s => s.WeightPct > 0.01 || s.WeightPct < 0).Select(s => s.Name).Order());
        Assert.InRange(reading.Sectors.Single(s => s.Name == "FIIs").WeightPct, 98.7, 98.8);
        // One fund without a code, of 1.03%, stays closed.
        Assert.Equal([PortfolioExposure.HoldingsPartial], reading.Reasons);
    }

    [Fact]
    public async Task TheRecordedFundOfDebenturesIsFixedIncome()
    {
        Record("KDIF11");
        var reading = await Read(new(Asset("KDIF11", "Fundos Listados", 100)));
        Assert.Empty(reading.Companies);
        Assert.Empty(reading.Reasons);
        // More than the whole, which the debts bring back to it.
        Assert.Equal(101.171, reading.Sectors.Single(s => s.Name == "Renda Fixa").WeightPct, 3);
        Assert.Contains(reading.Sectors, s => s is { Name: "Caixa", WeightPct: < 0 });
        Assert.Contains(reading.Sectors, s => s is { Name: "Derivativos", WeightPct: < 0 });
    }

    [Theory]
    [InlineData("HGLG11", "HGLG11")]
    [InlineData("BIVB39", "BIVB39")]
    [InlineData("ZZZZ11", "desconhecido")]
    public async Task TheRecordedFundWithoutACompositionIsNotOpenedAndNotAskedAgain(string symbol, string recording)
    {
        _provider.Whole[symbol] = _ => Recorded("funds-holdings." + recording);
        var reading = await Read(new(Asset(symbol, symbol.EndsWith("39", StringComparison.Ordinal) ? "BDRs" : "ETFs", 100)));
        Assert.Equal((0, new ExposureFund(symbol, null, false)), (reading.CoveragePct, Assert.Single(reading.Funds)));
        Assert.Equal([ReadingReasons.HoldingsUnavailable], reading.Reasons);
        _clock.Now += TimeSpan.FromDays(6);
        using var other = new MemoryCache(new MemoryCacheOptions());
        Assert.Null(await Reader(other).ReadAsync(symbol, default));
        Assert.Single(_provider.All);
    }

    [Fact]
    public async Task TheRecordedGlobalFundCostsItsTwentyOnePagesOnceAMonth()
    {
        RecordTheGlobalFund();
        var composition = (await Reader().ReadAsync("WRLD11", default))!;
        Assert.Equal(Enumerable.Range(1, 21), _provider.All.Select(s => int.Parse(s.Url.Split("&page=")[1])).Order());
        // A company of another exchange may come without a code, and what weighs nothing is not kept.
        Assert.Contains(new FundHolding(null, "Air Liquide SA", "equity", "França", null, 0.0486), composition.Holdings);
        Assert.Contains(new FundHolding("2330", "Taiwan Semiconductor Manufacturing Co Ltd", "equity", "Taiwan", null, 1.5136), composition.Holdings);
        Assert.DoesNotContain(composition.Holdings, h => h.WeightPct == 0 || h.Symbol is not null && h.WeightPct < 0.01);

        _clock.Now += TimeSpan.FromDays(29);
        using var other = new MemoryCache(new MemoryCacheOptions());
        await Reader(other).ReadAsync("WRLD11", default);
        Assert.Equal(21, _provider.All.Length);
        _clock.Now += TimeSpan.FromDays(2);
        using var later = new MemoryCache(new MemoryCacheOptions());
        await Reader(later).ReadAsync("WRLD11", default);
        Assert.Equal(42, _provider.All.Length);
    }

    [Fact]
    public async Task ALastPageThatDoesNotComeCostsAllOfThemAgainOnlyAfterSixHours()
    {
        RecordTheGlobalFund();
        (_provider.Refusal, _provider.RefusedPage) = (HttpStatusCode.BadGateway, "21");
        var reader = Reader();
        Assert.Null(await reader.ReadAsync("WRLD11", default));
        _clock.Now += TimeSpan.FromMinutes(359);
        Assert.Null(await reader.ReadAsync("WRLD11", default));
        Assert.Equal(21, _provider.All.Length);
        _clock.Now += TimeSpan.FromMinutes(2);
        _provider.Refusal = null;
        Assert.NotNull(await reader.ReadAsync("WRLD11", default));
        Assert.Equal(42, _provider.All.Length);
    }

    [Fact]
    public async Task AFirstPageThatDoesNotComeIsAskedAgainAfterFiveMinutes()
    {
        RecordTheGlobalFund();
        _provider.Refusal = HttpStatusCode.BadGateway;
        var reader = Reader();
        Assert.Null(await reader.ReadAsync("WRLD11", default));
        Assert.Single(_provider.All);
        _clock.Now += TimeSpan.FromMinutes(6);
        _provider.Refusal = null;
        Assert.NotNull(await reader.ReadAsync("WRLD11", default));
    }

    [Fact]
    public async Task TwoCompaniesOfTheRecordedFundWithOneCodeAreNotOne()
    {
        // SU is of Paris and of Toronto, and so is BN.
        RecordTheGlobalFund();
        var companies = (await Read(new(Asset("WRLD11", "ETFs", 100)))).Companies;
        Assert.Equal([("Schneider Electric SE", 0.1315), ("Suncor Energy Inc", 0.0836)], companies.Where(c => c.Symbol == "SU").Select(c => (c.Name, c.WeightPct)));
        Assert.Equal([("Brookfield Corp", 0.0714), ("Danone SA", 0.0411)], companies.Where(c => c.Symbol == "BN").Select(c => (c.Name, c.WeightPct)));

        // One held under such a code is of neither: the source does not tell of which it is. Any other code still adds up.
        companies = (await Read(new(Asset("WRLD11", "ETFs", 100), Asset("SU", "Stocks EUA", 50, "USD"), Asset("AAPL", "Stocks EUA", 50, "USD"), Asset("PETR4", "Ações BR", 100)))).Companies;
        Assert.True(companies.Single(c => c is { Symbol: "SU", DirectPct: > 0 }) is { IndirectPct: 0 });
        Assert.True(companies.Single(c => c.Symbol == "AAPL") is { DirectPct: > 0, IndirectPct: > 0 });
        Assert.True(companies.Single(c => c.Symbol == "PETR4") is { DirectPct: > 0, IndirectPct: > 0 });
    }

    [Fact]
    public async Task ACodeWrittenInTheNameIsReadWithTheKindTheCatalogHas()
    {
        Fund("TEST11", Row(40, null, name: "Ações - ABCD3"), Row(30, null, name: "Ações - FIIX11"), Row(10, null, name: "Recibo - FIIX13"), Row(20, "FIIY11"));
        var reading = await Read(new(Asset("ABCD4", "Ações BR", 100), Asset("TEST11", "ETFs", 100)), new(new() { ["FIIX11"] = "fii", ["FIIY11"] = "fii" }));
        Assert.True(Assert.Single(reading.Companies) is { Symbol: "ABCD4", DirectPct: 50, IndirectPct: 20 });
        Assert.Contains(new("FIIs", 30), reading.Sectors);
    }

    [Fact]
    public async Task TheShareHeldAndTheShareInsideTheFundAddUp()
    {
        Fund("TEST11", Row(5, "ABCD3"), Row(95, "WXYZ3"));
        var reading = await Read(new(Asset("ABCD3", "Ações BR", 100), Asset("TEST11", "ETFs", 200), Asset("CDB-1", "Renda Fixa", 700)));

        var company = reading.Companies.Single(c => c.Symbol == "ABCD3");
        Assert.Equal((11, 10, 1), (company.WeightPct, company.DirectPct, company.IndirectPct));
        Assert.Equal(["TEST11"], company.Via);
        Assert.Equal("Teste ABCD3", company.Name);
        Assert.True(reading.Companies[0] is { Symbol: "WXYZ3", WeightPct: 19, DirectPct: 0, IndirectPct: 19 });
        Assert.Equal((100, "brapi"), (reading.CoveragePct, reading.Source));
        Assert.Empty(reading.Reasons);
        Assert.Equal(new ExposureFund("TEST11", Recent, true), Assert.Single(reading.Funds));
        // The day is that of the portfolio read, in Brazil.
        Assert.Equal(("2026-12-29", "2026-12-30T01:30:00.0000000Z"), (reading.AsOf, reading.FetchedAt));
    }

    [Fact]
    public async Task AFundThatCannotBeOpenedLowersTheCoverageAndIsNamed()
    {
        Fund("TEST11", Row(100, "ABCD3"));
        var reading = await Read(new(Asset("TEST11", "ETFs", 300), Asset("NONE11", "Fundos Listados", 200), Asset("TD", "Tesouro", 500)));
        Assert.Equal(80, reading.CoveragePct);
        Assert.Equal([ReadingReasons.HoldingsUnavailable], reading.Reasons);
        Assert.Equal([new("TEST11", Recent, true), new("NONE11", null, false)], reading.Funds);
        Assert.DoesNotContain(reading.Companies, c => c.Symbol == "NONE11");
    }

    [Fact]
    public async Task OnlyTheCodeOfEachFundLeaves()
    {
        Fund("TEST11", Row(100, "ABCD3"));
        Fund("TEST12", Row(100, "WXYZ3"));
        var book = new Book(Asset("ABCD3", "Ações BR", 1234.56, quantity: 4321), Asset("TEST11", "ETFs", 6543.21, quantity: 8765),
            Asset("TEST12", "ETFs", 2222.23, quantity: 9876), Asset("FIIX11", "FIIs", 3333.34), Asset("CDB-1", "Renda Fixa", 4444.45));
        await Read(book);
        // The whole of what left, compared to the letter: there is no room in it for a weight, a quantity, a value or a holder.
        Assert.Equal(new[] { "TEST11", "TEST12" }.Select(f => new Sent("GET",
            $"https://brapi.dev/api/v2/funds/holdings?symbols={f}&view=lookthrough&limit=500&page=1", "Authorization: Bearer test-key", false)),
            _provider.All.OrderBy(s => s.Url));

        // Another holder, with other weights, reads the same composition: it is of nobody.
        await Read(new(Asset("TEST11", "ETFs", 1)), owner: "another-owner");
        Assert.Equal(2, _provider.All.Length);
        var kept = await _store.GetSharedListAsync("holdings-TEST11", default);
        Assert.DoesNotContain(Owner, string.Concat(kept!.Parts));
        Assert.DoesNotContain("6543", string.Concat(kept.Parts));
    }

    [Fact]
    public async Task EveryOtherClassIsItselfAndOutsideTheCompanies()
    {
        var reading = await Read(new(Asset("CDB-1", "Renda Fixa", 10), Asset("TD", "Tesouro", 20), Asset("PLAN", "Previdência / Outros", 10),
            Asset("COIN", "Cripto", 20), Asset("FIIX11", "FIIs", 40)));
        Assert.Empty(reading.Companies);
        Assert.Empty(reading.Funds);
        Assert.Empty(_provider.All);
        Assert.Equal(100, reading.CoveragePct);
        Assert.Equal([("FIIs", 40), ("Cripto", 20), ("Tesouro", 20), ("Previdência / Outros", 10), ("Renda Fixa", 10)],
            reading.Sectors.Select(s => (s.Name, s.WeightPct)));
        Assert.Equal([("Brasil", 80), ("Não informado", 20)], reading.Countries.Select(s => (s.Name, s.WeightPct)));
    }

    [Fact]
    public async Task WhatTheFundDoesNotOpenIsNotShownAsOpen()
    {
        // 60 opened, 25 in funds the source could not open, 10 in a real estate fund and 5 kept secret.
        Fund("TEST11", Row(60, "ABCD3"), Row(15, "BEEM39", "bdr", null, node: "etfBdr"), Row(10, "INNR11", "fund", node: "localFund"), Row(10, "FIIX11", "fund", node: "localFund"));
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)), new(new() { ["FIIX11"] = "fii" }));
        Assert.Equal(70, reading.CoveragePct);
        Assert.Equal([PortfolioExposure.HoldingsPartial], reading.Reasons);
        Assert.True(Assert.Single(reading.Funds).Covered);
        Assert.Equal("ABCD3", Assert.Single(reading.Companies).Symbol);
        Assert.Contains(new("FIIs", 10), reading.Sectors);

        // Nothing opened is the same as no composition.
        Fund("TEST12", Row(100, "INNR11", "fund", node: "localFund"));
        reading = await Read(new(Asset("TEST12", "ETFs", 100)));
        Assert.Equal((0, false), (reading.CoveragePct, Assert.Single(reading.Funds).Covered));
        Assert.Equal([ReadingReasons.HoldingsUnavailable], reading.Reasons);
    }

    [Fact]
    public async Task ACompositionAboveTheWholeNeverWeighsMoreThanTheFund()
    {
        Fund("TEST11", Row(100, "ABCD3"), Row(25, "WXYZ3"));
        var reading = await Read(new(Asset("TEST11", "ETFs", 50), Asset("CDB-1", "Renda Fixa", 50)));
        Assert.Equal(100, reading.CoveragePct);
        Assert.Equal([PortfolioExposure.HoldingsPartial], reading.Reasons);
        Assert.Equal([40d, 10], reading.Companies.Select(c => c.WeightPct));

        // The debts of a fund close its hundred. They are not a defect of the filing.
        Fund("TEST12", Row(103, "ABCD3"), Row(-3, null, "payable", null));
        reading = await Read(new(Asset("TEST12", "ETFs", 100)));
        Assert.Empty(reading.Reasons);
        Assert.Equal((100, 103), (reading.CoveragePct, reading.Companies[0].WeightPct));
        Assert.Contains(new("Caixa", -3), reading.Sectors);
    }

    [Theory]
    [InlineData(-170, false)]
    [InlineData(-190, true)]
    [InlineData(null, true)]
    public async Task AnOldCompositionIsUsedAndDeclared(int? days, bool old)
    {
        var date = days is { } d ? _clock.Now.AddDays(d).ToString("yyyy-MM-dd") : null;
        FundPages("TEST11", date, [Row(100, "ABCD3")]);
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)));
        Assert.Equal(old ? [PortfolioExposure.HoldingsStale] : [], reading.Reasons);
        Assert.Equal((date, true, 100), (reading.Funds[0].ReferenceDate, reading.Funds[0].Covered, reading.CoveragePct));
    }

    [Fact]
    public async Task ARowWithFieldsMissingIsNotTakenForSomethingElse()
    {
        _provider.Pages["TEST11"] = [new { holdings = new object[] { new { symbol = "ABCD3", assetClass = "equity", weightPercent = 40 },
            new { name = "No weight", assetClass = "equity" }, new { symbol = "WXYZ3", weightPercent = 20 }, new { assetClass = "foreign", weightPercent = 10 } } }];
        _provider.Pages["TEST12"] = [new { symbol = "TEST12", holdings = (object?)null, summary = (object?)null, pagination = (object?)null }];
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)));
        // Neither a company without a name nor a row without a class or a weight is invented.
        Assert.Equal((50, "ABCD3"), (reading.CoveragePct, Assert.Single(reading.Companies).Symbol));
        Assert.Equal([PortfolioExposure.HoldingsPartial, PortfolioExposure.HoldingsStale], reading.Reasons);
        Assert.False(Assert.Single((await Read(new(Asset("TEST12", "ETFs", 100)))).Funds).Covered);
    }

    [Fact]
    public async Task ThePapersOfOneCompanyAreOneCompanyAndAForeignOneIsNotMistakenForIt()
    {
        Fund("TEST11", Row(30, "ABCD4"), Row(30, "ABCD", "foreign", "US"), Row(20, null, "foreign", "DE", name: "Company AG"), Row(20, null, "foreign", "DE", name: "COMPANY AG"));
        var reading = await Read(new(Asset("ABCD3", "Ações BR", 50), Asset("ABCD3F", "Ações BR", 10), Asset("TEST11", "ETFs", 40)));
        Assert.Equal([("ABCD3", 72d), (null, 16), ("ABCD", 12)], reading.Companies.Select(c => (c.Symbol, c.WeightPct)));
        Assert.Equal([("Brasil", 72d), ("Alemanha", 16), ("Estados Unidos", 12)], reading.Countries.Select(c => (c.Name, c.WeightPct)));
    }

    [Fact]
    public async Task TheSameCompanyIsInOneSectorHeldOrInsideAFund()
    {
        Fund("TEST11", Row(50, "ABCD3", sector: "Finance"), Row(30, "GHIJ34", "bdr", "US", "Saúde"), Row(20, "FOOO", "foreign", "US"));
        var reading = await Read(new(Asset("ABCD3", "Ações BR", 50), Asset("TEST11", "ETFs", 50)), new(sectors: new() { ["ABCD3"] = "Financeiro" }));
        Assert.Equal([("Financeiro", 75d), ("Saúde", 15), ("Sem classificação", 10)], reading.Sectors.Select(s => (s.Name, s.WeightPct)));
    }

    [Fact]
    public async Task TheCatalogTellsAFundFromAShareAndFromARealEstateFund()
    {
        Fund("AGRO11", Row(100, null, "privateCredit"));
        Fund("BEEM39", Row(100, "FOOO", "foreign", "US"));
        // The class in the ledger is wrong for all but the last, a receipt of a foreign ETF by its number.
        var reading = await Read(new(Asset("AGRO11", "FIIs", 25), Asset("UNIT11", "FIIs", 25), Asset("FIIX11", "ETFs", 25), Asset("BEEM39", "BDRs", 25)),
            new(new() { ["AGRO11"] = "fi-agro", ["UNIT11"] = "unit", ["FIIX11"] = "fii", ["BEEM39"] = "bdr" }));
        Assert.Equal(["AGRO11", "BEEM39"], reading.Funds.Select(f => f.Symbol));
        Assert.Equal(["FOOO", "UNIT11"], reading.Companies.Select(c => c.Symbol).Order());
        Assert.Contains(new("FIIs", 25), reading.Sectors);
        Assert.Contains(new("Renda Fixa", 25), reading.Sectors);
    }

    [Fact]
    public async Task AFundOfAnotherExchangeIsDeclaredWithoutAsking()
    {
        var reading = await Read(new(Asset("FRGN", "ETFs", 100, "USD")));
        Assert.Equal((0, false), (reading.CoveragePct, Assert.Single(reading.Funds).Covered));
        Assert.Empty(_provider.All);
    }

    [Fact]
    public async Task APositionWithoutAPriceIsDeclaredAndAnEmptyPortfolioHasNoCoverage()
    {
        var unpriced = Asset("ABCD3", "Ações BR", 0) with { Pricing = new("last_quote", "2026-12-29", null, 10, "missing_price", 0, null, []) };
        var reading = await Read(new(unpriced, Asset("CDB-1", "Renda Fixa", 100)));
        Assert.Equal([PortfolioExposure.PositionsUnpriced], reading.Reasons);
        Assert.Empty(reading.Companies);

        reading = await Read(new());
        Assert.True(reading is { CoveragePct: null, Companies.Count: 0, Sectors.Count: 0, Countries.Count: 0, Funds.Count: 0, Reasons.Count: 0 });
    }

    [Fact]
    public async Task OnlyTheThirtyLargestCompaniesAreListed()
    {
        Fund("TEST11", [.. Enumerable.Range(1, 40).Select(i => Row(2.5 + (i - 20.5) / 100, $"C{i:000}3"))]);
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)));
        Assert.Equal(30, reading.Companies.Count);
        Assert.Equal("C0403", reading.Companies[0].Symbol);
        Assert.Equal(100, reading.CoveragePct);
    }

    [Fact]
    public async Task ThePortfolioThatChangedDuringTheReadingIsAConflict()
    {
        var listed = new Listed();
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new PortfolioExposure(new QueryPortfolioOverview(new Book(Asset("ABCD3", "Ações BR", 1)) { Moved = true }),
            Reader(), listed, listed, _clock).ExecuteAsync(Owner, default));
    }

    // The composition kept for everyone

    [Fact]
    public async Task TheCompositionIsAskedOnceAMonthAndServesEveryInstance()
    {
        Fund("TEST11", Row(100, "ABCD3"));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Reader().ReadAsync("TEST11", default)).Append(Reader().ReadAsync("test11.SA", default)));
        var asked = _provider.All.Length;
        Assert.InRange(asked, 1, 6); // six readers of their own, as six instances
        using var other = new MemoryCache(new MemoryCacheOptions());
        _clock.Now = _clock.Now.AddDays(29);
        Assert.Equal("ABCD3", Assert.Single((await Reader(other).ReadAsync("TEST11", default))!.Holdings).Symbol);
        Assert.Equal(asked, _provider.All.Length);
        _clock.Now = _clock.Now.AddDays(2);
        using var later = new MemoryCache(new MemoryCacheOptions());
        await Reader(later).ReadAsync("TEST11", default);
        Assert.Equal(asked + 1, _provider.All.Length);
    }

    [Fact]
    public async Task ManyReadersOfOneFundAskOnce()
    {
        Fund("TEST11", Row(100, "ABCD3"));
        var reader = Reader();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => reader.ReadAsync("TEST11", default)));
        Assert.Single(_provider.All);
        Assert.Equal(1, _store.Spend!.Sent); // counted in the quota
    }

    [Fact]
    public async Task EveryPageIsReadOrTheCompositionIsNotKnown()
    {
        FundPages("TEST11", Recent, [Row(50, "ABCD3")], [Row(30, "WXYZ3")], [Row(20, "GHIJ3")]);
        Assert.Equal(3, (await Reader().ReadAsync("TEST11", default))!.Holdings.Count);
        FundPages("TEST12", Recent, [Row(50, "ABCD3")], [Row(50, "WXYZ3")]);
        (_provider.Refusal, _provider.RefusedPage) = (HttpStatusCode.BadGateway, "2");
        Assert.Null(await Reader().ReadAsync("TEST12", default));
        Assert.Null(await _store.GetSharedListAsync("holdings-TEST12", default));
    }

    [Fact]
    public async Task TheDustOfALargeFundKeepsItsWeightWithoutItsNames()
    {
        Fund("TEST11", [Row(99, "ABCD3"), .. Enumerable.Range(1, 200).Select(i => Row(0.005, $"X{i}", "foreign", "US"))]);
        var fund = await Reader().ReadAsync("TEST11", default);
        Assert.Equal(2, fund!.Holdings.Count);
        Assert.Equal(100, fund.Holdings.Sum(h => h.WeightPct), 6);
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)));
        Assert.Equal((100, 1), (reading.CoveragePct, reading.Companies.Count));
    }

    [Fact]
    public async Task WhenTheSourceStopsTheLastCompositionStillServes()
    {
        Fund("TEST11", Row(100, "ABCD3"));
        await Reader().ReadAsync("TEST11", default);
        _clock.Now = _clock.Now.AddDays(200);
        _provider.Refusal = HttpStatusCode.BadGateway;
        using var cold = new MemoryCache(new MemoryCacheOptions());
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)), reader: Reader(cold));
        Assert.Equal((100, true), (reading.CoveragePct, reading.Funds[0].Covered));
        Assert.Equal([PortfolioExposure.HoldingsStale], reading.Reasons);

        // A fund that left the source does not erase what was known of it.
        _provider.Refusal = null;
        _provider.Pages.Clear();
        using var again = new MemoryCache(new MemoryCacheOptions());
        Assert.NotNull(await Reader(again).ReadAsync("TEST11", default));
        Assert.Single(Assert.Single((await _store.GetSharedListAsync("holdings-TEST11", default))!.Parts.Select(p => JsonSerializer.Deserialize<FundComposition[]>(p)!))[0].Holdings);
    }

    [Fact]
    public async Task AFundTheSourceDoesNotKnowIsNotAskedAgainForAWeek()
    {
        Assert.Null(await Reader().ReadAsync("NONE11", default));
        using var cold = new MemoryCache(new MemoryCacheOptions());
        Assert.Null(await Reader(cold).ReadAsync("NONE11", default));
        Assert.Single(_provider.All);
        _clock.Now = _clock.Now.AddDays(8);
        using var later = new MemoryCache(new MemoryCacheOptions());
        Assert.Null(await Reader(later).ReadAsync("NONE11", default));
        Assert.Equal(2, _provider.All.Length);
    }

    [Fact]
    public async Task WithoutQuotaNothingLeavesAndTheFundIsNotCovered()
    {
        _store.Spend = new(DateOnly.FromDateTime(DateTime.UtcNow), 0, 0) { Month = new(45_000, 500_000, DateTimeOffset.UtcNow) };
        var reading = await Read(new(Asset("TEST11", "ETFs", 100)));
        Assert.Equal((0, false), (reading.CoveragePct, reading.Funds[0].Covered));
        Assert.Null(await Reader(key: null).ReadAsync("TEST12", default));
        Assert.Null(await Reader().ReadAsync("../user/usage", default));
        Assert.Empty(_provider.All);
    }

    [Theory]
    [InlineData("ABCD3", "Finance", "Financeiro")]
    [InlineData("GHIJ34", "Health Technology", "Saúde")]
    [InlineData(null, "Something New", "Something New")]
    [InlineData("NONE3", null, null)]
    public async Task TheSectorIsTheOneOfTheExchangeAndThenTheOneOfTheSource(string? symbol, string? source, string? expected)
    {
        CatalogTicker[] rows = [new("ABCD3", "A", null, "stock", "Financeiro", "Utilities", null, null, true, 1, 0, 1, 1), new("GHIJ34", "G", null, "bdr", null, null, null, null, true, 1, 0, 1, 1)];
        await _store.SaveSharedListAsync("tickers", new(DateTimeOffset.UtcNow, [JsonSerializer.Serialize(rows)]), default);
        var catalog = new BrapiCatalog(new BrapiClient(new StubHttpClientFactory(_provider), new(_cache, _store), () => "test-key"), _store);
        Assert.Equal(expected, await new BrapiSectorReader(catalog).ReadSectorAsync(symbol, source, default));
        Assert.Empty(_provider.All);
    }

    [Fact]
    public async Task TheRouteAnswersWithTheExposureOfThePortfolio()
    {
        Fund("TEST11", Row(5, "ABCD3"), Row(95, "WXYZ3"));
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", "user@test.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton<IPortfolioOverview>(new Book(Asset("ABCD3", "Ações BR", 100), Asset("TEST11", "ETFs", 200), Asset("CDB-1", "Renda Fixa", 700)));
                services.AddSingleton(sp => new BrapiClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<BrapiBudget>(), () => "test-key"));
                services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _provider));
            });
        });
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/portfolio/exposure")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken("user@test.com", false));
        var text = await client.GetStringAsync("/api/v1/portfolio/exposure");
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(100, body.GetProperty("coveragePct").GetDouble());
        Assert.Equal(11, body.GetProperty("companies").EnumerateArray().Single(c => c.GetProperty("symbol").GetString() == "ABCD3").GetProperty("weightPct").GetDouble());
        Assert.All(_provider.All.Where(s => s.Url.Contains("brapi.dev/api/v2/funds", StringComparison.Ordinal)),
            s => Assert.Equal("https://brapi.dev/api/v2/funds/holdings?symbols=TEST11&view=lookthrough&limit=500&page=1", s.Url));
    }
}
