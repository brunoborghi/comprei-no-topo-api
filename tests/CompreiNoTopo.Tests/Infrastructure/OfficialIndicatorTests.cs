using CompreiNoTopo.Application.UseCases.Market;
using System.IO.Compression;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Jobs;
using ServerCorporateEvent = CompreiNoTopo.Application.DTOs.ServerCorporateEvent;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class OfficialIndicatorTests
{
    private static readonly DateOnly End = new(2026, 9, 30);

    [Fact]
    public void AlternativeCashNeedsCoverageAndSeparatesPreviousRights()
    {
        var report = new OfficialIndicators("TEST", "FIIs", "CVM+B3", DateTimeOffset.UtcNow);
        var payment = new CashObservation(End.AddDays(-380), End, 2, false);
        report.Distributions([], End, 100, [payment]);
        Assert.Empty(report.Metrics);
        report.Distributions([], End, 100, [payment, payment, new(End.AddYears(-2), End.AddYears(-2), 1, false)]);
        Assert.Equal(2, report.Metrics["paidYieldPct"].Value);
        Assert.Equal("provisional", report.Metrics["paidYieldPct"].Status);
    }

    [Fact]
    public void ParentRequiresAgreementAcrossStatements()
    {
        var s = new BrazilDisclosures.Statements();
        var date = new DateOnly(2025, 12, 31);
        s.Filings[("id", date)] = ("issuer", date, "x");
        s.Values[("id", date, "individual.3.11")] = 20;
        s.Values[("id", date, "5.05.01")] = 21;
        Assert.Null(BrazilDisclosures.Calculate(s, s, s, "id", date).Income);
        s.Values[("id", date, "5.05.01")] = 20;
        Assert.Equal(20, BrazilDisclosures.Calculate(s, s, s, "id", date).Income);
    }

    [Fact]
    public void ShareScaleIsSpecificToTheVerifiedFiling()
    {
        const string vale = "33.592.510/0001-54";
        Assert.Equal(1000d, Accounts.ShareScale(vale, End, 4255762));
        Assert.Equal(1d, Accounts.ShareScale(vale, End, 4255762000));
        Assert.Equal(1d, Accounts.ShareScale("other", End, 4255762));
        Assert.Null(Accounts.ShareScale(vale, End.AddMonths(3), 4255762));
        Assert.Null(Accounts.ShareScale(vale, End, 4255763));
    }

    [Fact]
    public void OfficialWinsOnlyForFreshMatchingIssuerAndNeverUnlocksWithheldFields()
    {
        var now = DateTimeOffset.UtcNow;
        var page = new MarketReading("fundamentus", now, new(41, 2, 4, 5, 8, 9, null, null), Cnpj: "issuer");
        var market = ConsolidatedMarket.Merge("Ações BR", [page], [], now, null);
        var report = new OfficialIndicators("KLBN4", "Ações BR", "CVM+B3", now) { IssuerId = "issuer" };
        report.Add("pvp", 1.5, "x", "price/book");
        var merged = market.Prefer("KLBN4", report, now);
        Assert.Equal(1.5, merged.Data.Pvp);
        Assert.Equal("CVM+B3", merged.Checks["pvp"].Selected);
        Assert.Equal("divergent", merged.Checks["pvp"].Status);
        Assert.Null(merged.Data.Pl);
        Assert.Null(merged.Data.RoePct);
        Assert.Equal(2, market.Prefer("KLBN4", report, now.AddDays(2)).Data.Pvp);
        report.IssuerId = "different";
        Assert.Equal(2, market.Prefer("KLBN4", report, now).Data.Pvp);
    }

    [Fact]
    public void CdiAccruesOnlyThroughLastObservedDayAndPensionNeverInventsBalance()
    {
        var first = new DateOnly(2026, 9, 28);
        PortfolioTransaction tx = new("1", "u", "2026-09-28", "Negociação", "Compra", "RDB-X", "Renda Fixa",
            1, 1000, 1000, 0, "Confirmado", "", YieldCurve: new("pct_cdi", 120, "CDI"));
        var rates = new Dictionary<DateOnly, double> { { first, 0.05 }, { first.AddDays(1), 0.05 } };
        var data = OfficialMarketCollector.PrivateMetrics("RDB-X", "Renda Fixa", [tx], rates, End);
        Assert.Equal(1000.60, data.Metrics["estimatedGrossBalance"].Value);
        Assert.Equal(first.AddDays(1), data.Period);
        Assert.Contains("verify_promotional_terms", data.Issues);
        var deficit = OfficialMarketCollector.PrivateMetrics("RDB-X", "Renda Fixa",
            [tx, tx with { Id = "2", Type = "Venda", TotalBrl = 1200 }], rates, End);
        Assert.Contains("2026-09-28", deficit.Metrics["unmatchedWithdrawal"].Formula);
        Assert.False(deficit.Metrics.ContainsKey("estimatedGrossBalance"));
        // The statement is named after the issuer of the contract. The legacy ticker keeps its name.
        var contract = new CustomProduct("p", "A", "CDB-X", "CDB X", "CDB", " Banco X ", "pct_cdi", 110);
        Assert.Equal("Banco X", OfficialMarketCollector.StatementSource("A", "CDB-X", "p", [contract]));
        Assert.Equal("Nubank", OfficialMarketCollector.StatementSource("A", "RDB-NU-CAIXA", null, [contract]));
        Assert.Equal("bank", OfficialMarketCollector.StatementSource("A", "CDB-X", null, [contract]));
        Assert.Equal("bank", OfficialMarketCollector.StatementSource("B", "CDB-X", "p", [contract]));
        Assert.Equal("bank", OfficialMarketCollector.StatementSource("A", "CDB-Y", "p", [contract]));

        var plan = OfficialMarketCollector.PrivateMetrics("PLAN", "Previdência / Outros", [tx], rates, End);
        Assert.Contains("participant_statement_required", plan.Issues);
        Assert.False(plan.Metrics.ContainsKey("estimatedGrossBalance"));
    }

    [Fact]
    public void UsesParentIncomeComparativeAndMeanEquity()
    {
        var now = new BrazilDisclosures.Statements();
        var annual = new BrazilDisclosures.Statements();
        var prior = new BrazilDisclosures.Statements();
        now.Filings[("id", End)] = ("issuer", End, "v1");
        now.Values[("id", End, "3.11.01")] = 8;
        now.Values[("id", End, "prior.3.11.01")] = 5;
        annual.Values[("id", new(2025, 12, 31), "3.11.01")] = 7;
        now.Values[("id", End, "2.07.01")] = 110;
        prior.Values[("id", End.AddYears(-1), "2.07.01")] = 90;
        now.Values[("id", End, "on")] = 10;
        now.Values[("id", End, "pn")] = 0;
        var report = new OfficialIndicators("BBAS3", "Ações BR", "CVM", DateTimeOffset.UtcNow);
        BrazilDisclosures.Calculate(now, annual, prior, "id", End).Apply(report, new Dictionary<string, double> { { "BBAS3", 8 } });
        Assert.Equal(10, report.Metrics["roePct"].Value);
        Assert.Equal(8, report.Metrics["pl"].Value);
        Assert.False(report.Metrics.ContainsKey("roicPct"));
        Assert.False(report.Filter("pl").Metrics.ContainsKey("pl"));
    }

    [Fact]
    public void SeparatesGrossRightsFromPayments()
    {
        var report = new OfficialIndicators("PETR4", "Ações BR", "CVM+B3", DateTimeOffset.UtcNow);
        ServerCorporateEvent Row(string id, int record, int paid, double value) =>
            new(id, "PETR4", "jcp", End.AddDays(record).ToString("yyyy-MM-dd"), End.AddDays(paid).ToString("yyyy-MM-dd"),
                value, null, null, null, "BRL", "b3", "JCP", RecordDate: End.AddDays(record));
        report.Distributions([Row("old", -500, -401, 1), Row("a", -380, -360, 2), Row("b", -4, 10, 3)], End, 100);
        Assert.Equal(3, report.Metrics["dividendYieldPct"].Value);
        Assert.Equal(2, report.Metrics["paidYieldPct"].Value);
    }

    [Fact]
    public void AnnualSecReadsOnlySameAccessionAndCurrency()
    {
        using var doc = JsonDocument.Parse("""
            {"cik":123,"facts":{"us-gaap":{
              "NetIncomeLoss":{"units":{"USD":[{"form":"10-K","start":"2025-01-01","end":"2025-12-31","filed":"2026-02-01","accn":"A","val":10}]}},
              "StockholdersEquity":{"units":{"USD":[{"form":"10-K","end":"2025-12-31","filed":"2026-02-01","accn":"A","val":110},{"form":"10-K","end":"2024-12-31","filed":"2026-02-01","accn":"A","val":90}]}},
              "Revenues":{"units":{"BRL":[{"form":"10-K","start":"2025-01-01","end":"2025-12-31","filed":"2026-02-01","accn":"A","val":200}]}}
            }}}
            """);
        var report = new OfficialIndicators("XYZ", "Stocks EUA", "SEC", new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)) { IssuerId = "0000000123" };
        EdgarDisclosures.ParseAnnual(doc.RootElement, report);
        Assert.Equal(10, report.Metrics["roePct"].Value);
        Assert.False(report.Metrics.ContainsKey("netMarginPct"));
        report.IssuerId = "0000000124";
        Assert.Throws<InvalidDataException>(() => EdgarDisclosures.ParseAnnual(doc.RootElement, report));
    }

    [Theory]
    [InlineData("BRK-B", "Stocks EUA")]
    [InlineData("ROXO34", "BDRs")]
    [InlineData("BTC", "Cripto")]
    [InlineData("RDB-TEST", "Renda Fixa")]
    [InlineData("TEST-PLAN", "Previdência / Outros")]
    [InlineData("TESOURO-IPCA45", "Tesouro")]
    public void AcceptsOwnedActivePositions(string ticker, string category)
    {
        var asset = new Dictionary<string, object> { { "ticker", ticker }, { "assetClass", category }, { "ownerId", "u" }, { "quantity", 1L } };
        Assert.Equal((ticker, category), PortfolioFundamentalsWorker.Position("u", asset));
        Assert.Null(PortfolioFundamentalsWorker.Position("x", asset));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Optional")]
    [IntegrationFact("OFFICIAL_FIXTURES", null)]
    public void VerifyPublicArchivesWhenProvided()
    {
        var folder = Environment.GetEnvironmentVariable("OFFICIAL_FIXTURES")!;
        ZipArchive Open(string key) => ZipFile.OpenRead(Path.Combine(folder, key + ".bin"));
        var date = new DateOnly(2026, 12, 23);
        using var prices = Open("b3");
        var close = BrazilDisclosures.ReadPrices(prices, date);
        Assert.Equal(41.04, close["PETR4"]);
        var unip = MarketPage.Parse(File.ReadAllText(Path.Combine(folder, "iUNIP6.html")), "UNIP6", false,
            "investidor10", DateTimeOffset.UtcNow);
        Assert.Equal(7058001000d, unip.FirmValue);
        foreach (var ticker in new[] { "PETR4", "VGIP11" })
        {
            var fundTicker = ticker == "VGIP11";
            var raw = File.ReadAllText(Path.Combine(folder, ticker[..4] + ".json"));
            var events = fundTicker ? B3OfficialMarketDataService.ParseFundDividendsJson(ticker, raw) :
                B3OfficialMarketDataService.ParseCompanyDividendsJson(ticker, raw);
            var report = new OfficialIndicators(ticker, fundTicker ? "FIIs" : "Ações BR", "CVM+B3", DateTimeOffset.UtcNow);
            var page = MarketPage.Parse(File.ReadAllText(Path.Combine(folder, "i" + ticker + ".html")),
                ticker, fundTicker, "investidor10", DateTimeOffset.UtcNow);
            report.Distributions(events, date, close[ticker], page.Cash);
            Assert.Equal(fundTicker ? 15.85 : 12.36, Math.Round(report.Metrics["dividendYieldPct"].Value!.Value, 2));
            Assert.Equal(fundTicker ? 15.85 : 11.77, Math.Round(report.Metrics["paidYieldPct"].Value!.Value, 2));
        }
        using var funds = Open("fii");
        var allFunds = BrazilDisclosures.ReadFunds(funds, date, default);
        foreach (var symbol in new[] { "GARE11", "MALL11", "BTLG11", "HGRU11", "MCCI11", "VGIP11", "XPLG11", "VISC11" })
            Assert.True(allFunds[symbol].Book > 0);
        var fund = allFunds["GARE11"];
        Assert.Equal(0.81, Math.Round(close["GARE11"] / fund.Book, 2));
        using var itr = Open("itr");
        using var dfp = Open("dfp");
        using var old = Open("old");
        var current = BrazilDisclosures.ReadStatements(itr, 2026, default);
        var year = BrazilDisclosures.ReadStatements(dfp, 2025, default);
        var previous = BrazilDisclosures.ReadStatements(old, 2025, default);
        foreach (var (ticker, id, metric, expected) in new[]{
            ("PETR4","33.000.167/0001-01","roicPct",17.23),
            ("BBSE3","17.344.597/0001-94","netIncome",9188294000d),
            ("VAMO3","23.373.000/0001-32","netIncome",416275000d),
            ("KLBN4","89.637.490/0001-45","netIncome",69421000d),
            ("KLBN11","89.637.490/0001-45","netIncome",69421000d),
            ("BBAS3","00.000.000/0001-91","roePct",5.98),
            ("BBAS3","00.000.000/0001-91","pl",7.51),
            ("VALE3","33.592.510/0001-54","roicPct",5.96),
            ("VALE3","33.592.510/0001-54","pl",107.17),
            ("VALE3","33.592.510/0001-54","evEbitda",7.04),
            ("AURE3","28.594.234/0001-23","pvp",1.09),
            ("ITSA4","61.532.644/0001-15","pvp",1.47),
            ("KLBN11","89.637.490/0001-45","roicPct",4.23)})
        {
            var report = new OfficialIndicators(ticker, "Ações BR", "CVM", DateTimeOffset.UtcNow);
            BrazilDisclosures.Calculate(current, year, previous, id, End).Apply(report, close);
            Assert.Equal(expected, Math.Round(report.Metrics[metric].Value!.Value, 2));
        }
        using var facts = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "sec.bin")));
        var google = new OfficialIndicators("GOOG", "Stocks EUA", "SEC", new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero)) { IssuerId = "0001652044" };
        EdgarDisclosures.ParseAnnual(facts.RootElement, google);
        Assert.True(google.Metrics["roePct"].Value > 0);
        foreach (var file in Directory.EnumerateFiles(folder, "sec??????????.bin"))
        {
            var cik = Path.GetFileNameWithoutExtension(file)[3..];
            if (cik.Length != 10 || !cik.All(char.IsAsciiDigit)) continue;
            using var other = JsonDocument.Parse(File.ReadAllBytes(file));
            var issuer = new OfficialIndicators("TEST", "Stocks EUA", "SEC", google.CollectedAt) { IssuerId = cik };
            EdgarDisclosures.ParseAnnual(other.RootElement, issuer);
            if (cik == "0001045810") Assert.True(issuer.Metrics.ContainsKey("roePct"));
            if (cik == "0002130357") Assert.Contains("no_structured_annual_filing", issuer.Issues);
            else Assert.True(issuer.Metrics.ContainsKey("netIncome"), cik);
        }
        foreach (var symbol in new[] { "IRS", "PAM", "NU", "ANT" })
        {
            var path = Path.Combine(folder, symbol + "-2.json");
            if (!File.Exists(path)) continue;
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var issuer = new OfficialIndicators(symbol, "Stocks EUA", "SEC", google.CollectedAt);
            Assert.False(EdgarDisclosures.Supplement(json.RootElement, "OTHER", null, issuer));
            Assert.True(EdgarDisclosures.Supplement(json.RootElement, symbol, null, issuer), symbol);
            Assert.Equal("provisional", issuer.Metrics["netIncome"].Status);
            Assert.False(EdgarDisclosures.Supplement(json.RootElement, symbol, null, issuer));
        }
    }
}
