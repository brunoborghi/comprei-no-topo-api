using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class MarketPageTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private const string Page = """
        <h1>PETR4</h1><h2>Petrobras</h2>
        <span>P/L</span> 3,76 P/VP 1,05 DY 12,39% ROE 27,82% LPA 10,89
        Nome da Empresa: Petrobras SA CNPJ: 33.000.167/0001-01
        """;

    [Fact]
    public void MatchesIssuerAndCompilesChecks()
    {
        var first = MarketPage.Parse(Page, "PETR4", false, "investidor10", Now);
        Assert.Equal("Petrobras SA", first.LegalName);
        Assert.Equal("33.000.167/0001-01", first.Cnpj);
        Assert.Throws<InvalidDataException>(() => MarketPage.Parse(Page, "PETR3", false, "investidor10", Now));
        var second = MarketPage.Parse("<h1>PETR4 - PETROBRAS</h1>P/L format_quote 3,77 P/VP 1,40 ROIC 16,12%",
            "PETR4", false, "statusinvest", Now);
        var result = ConsolidatedMarket.Merge("Ações BR", [first, second], [], Now, "roePct");
        Assert.Equal("consistent", result.Checks["pl"].Status);
        Assert.Equal("divergent", result.Checks["pvp"].Status);
        Assert.Equal("single", result.Checks["roicPct"].Status);
        Assert.Equal(16.12, result.Data.RoicPct);
        Assert.Null(result.Data.RoePct);
        Assert.Null(result.Sources[0].Values.RoePct);
        Assert.Equal(1.05, result.Data.Pvp);
        var conflict = ConsolidatedMarket.Merge("Ações BR", [first, second with { Cnpj = "11.728.688/0001-47" }], [], Now, null);
        Assert.Null(conflict.Cnpj);
        Assert.Null(conflict.Data.Pl);
        Assert.Equal("conflict", conflict.IdentityStatus);
    }

    [Fact]
    public void ExcludesExpiredReadings()
    {
        var row = MarketPage.Parse("<h1>HGLG11 - PÁTRIA LOG</h1>P/VP 0,89 Val. patrim. p/cota R$ 166,91",
            "HGLG11", true, "statusinvest", Now);
        var result = ConsolidatedMarket.Merge("FIIs", [row, row with { Source = "investidor10", CollectedAt = Now.AddDays(-2) }], [], Now, null);
        Assert.Single(result.Sources);
        Assert.Equal(166.91, result.Data.Vpa);
        Assert.Null(result.Data.Pl);
    }

    [Fact]
    public void FundCanSupplyMissingFieldsWithoutOverwritingTheBaseline()
    {
        var row = MarketPage.Parse("""
            <h1>HGLG11</h1><h2>PÁTRIA LOG</h2> DY (12M) 9,11% P/VP 0,89
            VACÂNCIA 2,70% VAL. PATRIMONIAL P/ COTA R$ 166,91
            Razão Social Fundo Logística CNPJ 11.728.688/0001-47
            """, "HGLG11", true, "investidor10", Now);
        Assert.Equal("11.728.688/0001-47", row.Cnpj);
        Assert.Equal(9.11, row.Values.DividendYieldPct);
        var baseline = new MarketReading("fundamentus", Now,
            new(null, 0.90, null, null, null, null, null, null));
        var result = ConsolidatedMarket.Merge("FIIs", [baseline, row], ["statusinvest"], Now, null);
        Assert.Equal(0.90, result.Data.Pvp);
        Assert.Equal(2.70, result.Data.VacancyPct);
        Assert.Equal("investidor10", result.Checks["vacancyPct"].Selected);
        Assert.Equal("fundamentus", result.Checks["pvp"].Selected);
        Assert.Null(MarketPage.Parse(Page.Replace("0001-01", "0001-02"), "PETR4", false, "investidor10", Now).Cnpj);
    }
}
