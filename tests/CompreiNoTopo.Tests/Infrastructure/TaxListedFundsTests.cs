using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Rules decided by the owner on 2026-12-30: FI-Infra is exempt, Fiagro follows the real estate funds,
// FIP, FIDC and what the catalog does not know stay out of the calculation.
public sealed class TaxListedFundsTests
{
    private const string Class = "Fundos Listados";
    private static readonly DateOnly Today = new(2026, 12, 25);
    private static readonly Dictionary<string, string?> Kinds = new()
    {
        ["INFR11"] = "fi-infra",
        ["AGRO11"] = "fi-agro",
        ["PART11"] = "fip",
        ["CRED11"] = "fidc",
        ["FUND11"] = "fii"
    };

    private static PortfolioTransaction T(string day, string symbol, string type, int units, double gross, double fee = 0, string product = Class) =>
        new($"{symbol}-{day}-{type}", "u", day, "Negociação", type, symbol, product, units, null, gross, fee, "Confirmado", "");

    private static PortfolioSnapshot Data(params PortfolioTransaction[] rows) =>
        new("u", [], [.. rows], [], [], [], new(), "", Coverage: new(1, 1, rows.Length, 0, 0, true, "current"));

    private static TaxReport Report(PortfolioSnapshot data, TaxInputs? inputs = null, Dictionary<string, string?>? kinds = null)
    {
        inputs?.Validate(data, Today);
        return TaxReport.Build(data, "u", 2026, Today, inputs, fundKinds: kinds ?? Kinds);
    }

    private static TaxPeriod Month(TaxReport report, int month) => report.Assessment!.Periods[month - 1];
    private static TaxBalance Row(TaxReport report, int month, string mode) => Month(report, month).Balances.Single(b => b.Mode == mode);
    private static TaxBalance Listed(TaxReport report, int month, string mode) => Month(report, month).ListedFunds.Single(b => b.Mode == mode);
    private static TaxLine Line(TaxReport report, string title) =>
        report.Sections.Single(s => s.Title == "Apuração").Rows.Single(r => r.Title == title);

    [Fact]
    public void GainOnAnInfrastructureFundIsExemptAndTouchesNoOtherGroup()
    {
        // The sale of shares alone is within the R$ 20,000 of the month. The fund does not take from that limit.
        var report = Report(Data(
            T("2026-01-05", "INFR11", "Compra", 100, 10000, 2), T("2026-02-05", "INFR11F", "Venda", 100, 12000, 3),
            T("2026-01-05", "ABCD3", "Compra", 10, 18000, 0, "Ações BR"), T("2026-02-05", "ABCD3", "Venda", 10, 19000, 0, "Ações BR")));
        var fund = Listed(report, 2, "fi_infra");
        Assert.Equal((12000m, 10002m, 3m, 1995m, 1995m), (fund.Sales, fund.Cost, fund.Fees, fund.Result, fund.Exempt));
        Assert.Equal((0m, 0m, 0m), (fund.Remaining, fund.Base, fund.Estimate));
        var common = Row(report, 2, "common");
        Assert.Equal((19000m, 1000m, 1000m, 0m), (common.Sales, common.Result, common.Exempt, common.Estimate));
        Assert.Equal(0m, Row(report, 2, "fii").Sales);
        Assert.Equal((2995m, 0m), (Month(report, 2).Result, Month(report, 2).Estimate));
        Assert.Equal(31000m, report.AnnualSalesBrl);
        Assert.Contains("ganho isento R$ 1.995,00", Line(report, "02/2026 · FI-Infra").Detail.Replace('\u00a0', ' '));
        Assert.DoesNotContain(Month(report, 2).Warnings, w => w.Contains("INFR11"));
    }

    [Fact]
    public void LossOnAnInfrastructureFundOffsetsNothing()
    {
        var report = Report(Data(
            T("2026-01-05", "INFR11", "Compra", 10, 1000), T("2026-02-05", "INFR11", "Venda", 10, 400),
            T("2026-01-05", "FUND11", "Compra", 10, 1000, 0, "FIIs"), T("2026-02-05", "FUND11", "Venda", 10, 1500, 0, "FIIs"),
            T("2026-01-05", "INFR11", "Compra", 10, 1000) with { Id = "again" }, T("2026-03-05", "INFR11", "Venda", 10, 1300)));
        var loss = Listed(report, 2, "fi_infra");
        Assert.Equal((-600m, 0m, 0m, 0m), (loss.Result, loss.Exempt, loss.Remaining, loss.Estimate));
        Assert.Equal((500m, 100m), (Row(report, 2, "fii").Base, Row(report, 2, "fii").Estimate));
        Assert.Equal((0m, 300m), (Listed(report, 3, "fi_infra").Used, Listed(report, 3, "fi_infra").Exempt));
        Assert.All(["common", "day_trade", "fii"], mode => Assert.Equal(0m, Row(report, 12, mode).Remaining));
        Assert.Empty(Month(report, 4).ListedFunds);
    }

    [Fact]
    public void AnUnknownCostIsNeverAGainNorALoss()
    {
        var report = Report(Data(T("2026-02-05", "INFR11", "Venda", 10, 400)));
        var row = Listed(report, 2, "fi_infra");
        Assert.Null(row.Cost);
        Assert.Null(row.Result);
        Assert.Null(Month(report, 2).Result);
        // The rate is zero whatever the result is.
        Assert.Equal(0m, row.Estimate);
        Assert.Contains("ganho isento a conferir", Line(report, "02/2026 · FI-Infra").Detail);
        Assert.Contains(Month(report, 2).Warnings, w => w.Contains("INFR11") && w.Contains("falta custo"));
        Assert.NotNull(Row(report, 2, "common").Estimate);
    }

    [Fact]
    public void AgribusinessFundIsInTheGroupOfTheRealEstateFunds()
    {
        var report = Report(Data(
            T("2026-01-05", "FUND11", "Compra", 10, 1000, 0, "FIIs"), T("2026-02-05", "FUND11", "Venda", 10, 700, 0, "FIIs"),
            T("2026-01-05", "AGRO11", "Compra", 20, 2000), T("2026-03-05", "AGRO11", "Venda", 10, 1500), T("2026-04-05", "AGRO11", "Venda", 10, 900)));
        var gain = Row(report, 3, "fii");
        Assert.Equal((500m, 0m, 300m, 200m, 40m), (gain.Result, gain.Exempt, gain.Used, gain.Base, gain.Estimate));
        Assert.Equal(100m, Row(report, 4, "fii").Remaining);
        Assert.All(report.Assessment!.Periods, p => Assert.Empty(p.ListedFunds));
        Assert.Equal(0m, Row(report, 3, "common").Sales);
    }

    [Fact]
    public void IntradayAgribusinessFundFollowsTheRealEstateFundsAndInfrastructureIsLeftToReview()
    {
        PortfolioTransaction[] rows = [T("2026-02-05", "AGRO11", "Compra", 10, 100), T("2026-02-05", "AGRO11", "Venda", 10, 130),
            T("2026-03-05", "INFR11", "Compra", 10, 100), T("2026-03-05", "INFR11", "Venda", 10, 130)];
        var undocumented = Report(Data(rows));
        Assert.Null(Row(undocumented, 2, "fii").Result);
        Assert.Null(Listed(undocumented, 3, "review").Result);
        Assert.All(["common", "day_trade"], mode => Assert.Equal(0m, Row(undocumented, 12, mode).Remaining));

        var report = Report(Data(rows), TaxInputs.Empty with { Executions = [.. rows.Select((t, i) => new TaxExecution(t.Id, null, "A", i + 1))] });
        Assert.Equal((30m, 6m), (Row(report, 2, "fii").Result, Row(report, 2, "fii").Estimate));
        var review = Assert.Single(Month(report, 3).ListedFunds);
        Assert.Equal(("review", 130m), (review.Mode, review.Sales));
        Assert.Null(review.Estimate);
        Assert.Contains(Month(report, 3).Warnings, w => w.Contains("INFR11") && w.Contains("day trade") && w.Contains("a conferir"));
        Assert.Equal(0m, Row(report, 3, "fii").Remaining);
    }

    [Theory]
    [InlineData("PART11", "FIP")]
    [InlineData("CRED11", "FIDC")]
    [InlineData("GONE11", "catálogo")]
    [InlineData("FUND11", "catálogo")] // A real estate fund recorded in the class of the listed funds has no rule here.
    public void WithoutARuleTheSaleIsLeftOutAndMarked(string ticker, string reason)
    {
        var report = Report(Data(
            T("2026-01-05", ticker, "Compra", 10, 1000), T("2026-02-05", ticker, "Venda", 10, 1500, 1),
            T("2026-01-05", "ABCD11", "Compra", 10, 1000, 0, "BDRs"), T("2026-02-05", "ABCD11", "Venda", 10, 2000, 0, "BDRs"), T("2026-03-06", "ABCD11", "Compra", 1, 10, 0, "BDRs")),
            TaxInputs.Empty with { Openings = [new(2026, "common", 0)], Receipts = [.. Enumerable.Range(1, 12).Select(m => new TaxReceipt(2026, m, 0, 0, 0, null, m == 1 ? 0 : null))] });
        var row = Assert.Single(Month(report, 2).ListedFunds);
        Assert.Equal(("review", 1500m), (row.Mode, row.Sales));
        Assert.Equal((null, null, null, null, null), (row.Cost, row.Result, row.Remaining, row.Base, row.Estimate));
        Assert.Contains(Month(report, 2).Warnings, w => w.Contains(ticker) && w.Contains(reason) && w.Contains("a conferir"));
        var line = Line(report, "02/2026 · Fundos a conferir");
        Assert.Contains("imposto a conferir", line.Detail);
        Assert.DoesNotContain("R$ 0,00", line.Detail.Replace('\u00a0', ' '));
        // The other groups go on, and the total of the month does not pretend to be complete.
        Assert.Equal(150m, Row(report, 2, "common").Estimate);
        Assert.Null(Month(report, 2).Estimate);
        Assert.Null(Month(report, 2).Settlement!.Principal);
        Assert.Null(Month(report, 2).Settlement!.Outstanding);
        Assert.True(Month(report, 2).Settlement!.Provisional);
        Assert.Equal(0m, Month(report, 3).Settlement!.Principal);
        Assert.False(Month(report, 1).Settlement!.Provisional);
        Assert.True(Month(report, 3).Settlement!.Provisional);
        Assert.Equal(0m, Month(report, 3).Estimate);
        var holding = report.Assessment!.Holdings.Single(h => h.Ticker == ticker);
        Assert.Equal((Class, 0m, 0m), (holding.Product, holding.Closing, holding.Units));
    }

    [Fact]
    public void AFundRecordedAsARealEstateOneKeepsItsRuleAndTheReportSaysSo()
    {
        PortfolioTransaction[] rows = [T("2026-01-05", "INFR11", "Compra", 10, 1000, 0, "FIIs"), T("2026-02-05", "INFR11", "Venda", 10, 1500, 0, "FIIs"),
            T("2026-01-05", "FUND11", "Compra", 10, 1000, 0, "FIIs"), T("2026-01-05", "GONE11", "Compra", 10, 1000, 0, "FIIs"),
            T("2026-01-05", "PART11", "Compra", 10, 1000)];
        var report = Report(Data(rows));
        Assert.Equal(100m, Row(report, 2, "fii").Estimate);
        var notice = Assert.Single(report.Assessment!.ClassNotices);
        Assert.Equal(("INFR11", "FIIs", "fi-infra"), (notice.Ticker, notice.AssetClass, notice.Kind));
        Assert.Contains("FI-Infra", notice.Message);
        Assert.Empty(Report(Data(rows), kinds: []).Assessment!.ClassNotices);
    }

    [Fact]
    public void WithoutListedFundsTheCatalogChangesNothing()
    {
        var data = Data(T("2026-01-05", "FUND11", "Compra", 10, 1000, 0, "FIIs"), T("2026-02-05", "FUND11", "Venda", 10, 1500, 0, "FIIs"),
            T("2026-01-05", "ABCD3", "Compra", 10, 30000, 0, "Ações BR"), T("2026-02-05", "ABCD3", "Venda", 10, 40000, 0, "Ações BR"));
        Assert.Equal(JsonSerializer.Serialize(Report(data, kinds: [])), JsonSerializer.Serialize(Report(data)));
        Assert.All(Report(data).Assessment!.Periods, p => Assert.Empty(p.ListedFunds));
        Assert.Equal("RV-BR-2025-2026.v2", Report(data).Assessment!.Rules);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
    }

    private sealed class Store : ITaxInputsStore
    {
        public Task<TaxInputs> ReadTaxInputsAsync(string uid, long epoch, CancellationToken ct) => Task.FromResult(TaxInputs.Empty);
        public Task SaveTaxInputsAsync(string uid, PortfolioCoverage coverage, TaxInputs inputs, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FundKinds(Func<string, string?> read) : IListedFundKindReader
    {
        public List<string> Asked { get; } = [];
        public Task<string?> ReadKindAsync(string ticker, CancellationToken ct)
        {
            Asked.Add(ticker);
            return Task.FromResult(read(ticker));
        }
    }

    private static TaxPortfolioHandler Handler(IListedFundKindReader? kinds)
    {
        var book = new PortfolioUseCasesTests.FakePortfolioRepository();
        book.Transactions.AddRange([T("2026-01-05", "INFR11.SA", "Compra", 10, 1000), T("2026-02-05", "INFR11.SA", "Venda", 10, 1500),
            T("2026-01-05", "FUND11F", "Compra", 10, 1000, 0, "FIIs"), T("2026-02-05", "FUND11", "Venda", 10, 1500, 0, "FIIs"),
            T("2026-01-05", "ABCD3", "Compra", 10, 100, 0, "Ações BR")]);
        book.CoverageOverride = new(1, 1, 5, 0, 0, true, "current");
        return new(book, new Store(), new Clock(), fundKinds: kinds);
    }

    [Fact]
    public async Task TheHandlerAsksOncePerFundByItsCanonicalTicker()
    {
        var kinds = new FundKinds(Kinds.GetValueOrDefault);
        var read = await Handler(kinds).ReadAsync("u", 2026, null, default);
        Assert.Equal(["FUND11", "INFR11"], kinds.Asked.Order(StringComparer.Ordinal));
        Assert.Equal(500m, Listed(read!, 2, "fi_infra").Exempt);
        var saved = await Handler(kinds).SaveAsync("u", new(2026, 1, TaxInputs.Empty), null, default);
        Assert.Equal(500m, Listed(saved!, 2, "fi_infra").Exempt);
    }

    [Fact]
    public async Task ACatalogThatCannotBeReadLeavesOnlyTheListedFundsToReview()
    {
        foreach (var kinds in new IListedFundKindReader?[] { null, new FundKinds(_ => null), new FundKinds(_ => throw new TimeoutException()) })
        {
            var report = await Handler(kinds).ReadAsync("u", 2026, null, default);
            Assert.Null(Listed(report!, 2, "review").Estimate);
            Assert.Equal(100m, Row(report!, 2, "fii").Estimate);
            Assert.Equal(0m, Row(report!, 2, "common").Estimate);
        }
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handler(new FundKinds(_ => throw new OperationCanceledException(gone.Token)))
            .ReadAsync("u", 2026, null, gone.Token));
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("The assessment reads only what is stored.");
        }
    }

    [Fact]
    public async Task TheKindComesFromTheStoredCatalogWithoutTheNetworkEvenWhenItIsOld()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var net = new NoNetwork();
        var http = new StubHttpClientFactory(net);
        var repo = new InMemorySharedMarketRepository();
        IListedFundKindReader Reader() => new BrapiCatalog(new(http, new(cache, repo), () => "test-key"), repo);
        Assert.Null(await Reader().ReadKindAsync("INFR11", default));
        await repo.SaveSharedListAsync("tickers", new(DateTimeOffset.UtcNow.AddDays(-9), [JsonSerializer.Serialize(new[]
            { new CatalogTicker("INFR11", "Teste", null, "fi-infra", null, null, null, null, true, null, null, null, null) })]), default);
        var reader = Reader();
        Assert.Equal("fi-infra", await reader.ReadKindAsync("INFR11", default));
        Assert.Null(await reader.ReadKindAsync("GONE11", default));
        Assert.Equal(0, net.Calls);
    }

    [Fact]
    public void TheHostGivesTheCatalogToTheAssessment()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
        Assert.Same(factory.Services.GetService(typeof(BrapiCatalog)), factory.Services.GetService(typeof(IListedFundKindReader)));
    }
}
