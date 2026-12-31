using System.Text.Json;
using CompreiNoTopo.Api.Contracts;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Jobs;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// A fund has two vacancies, each with its own field, and one yield for every route.
public sealed class FundVacancyAndYieldTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly FundamentusRow None = new(null, null, null, null, null, null, null, null);
    private const string Cnpj = "11.222.333/0001-81", Url = "https://example.com/report";

    private static OfficialIndicators Own(params (string Key, double Value)[] metrics)
    {
        var report = new OfficialIndicators("TEST11", "FIIs", "CVM+B3", Now) { IssuerId = Cnpj };
        foreach (var (key, value) in metrics) report.Add(key, value, "x", "own");
        return report;
    }

    private static ConsolidatedMarket? Answer(FundamentusRow? provided, OfficialIndicators? own, DateTimeOffset? at = null, string ticker = "TEST11", string? missing = null) =>
        MarketEnrichment.Answer(ticker, "FIIs", provided is null ? null : new("brapi", at ?? Now, provided, "Synthetic", Cnpj), own, Now, null, missing);

    private static FiiReading Fund(double? yield = 9.9, string? cnpj = "11222333000181") => new("TEST11", "Synthetic", cnpj, null, null, null, "brapi",
        Now.ToString("O"), [], new("2026-12-30", 100, 110, 0.91, yield, null, null, null), [], null, [], [], null);

    [Fact]
    public void TheVacancyOfTheProviderGoesOutForEveryFund()
    {
        // The one fund whose vacancy was the one of the manager.
        var row = (None with { VacancyPct = 10.1 }).Withhold("BTLG11");
        var item = Answer(row, null, ticker: "BTLG11")!;
        Assert.Equal((10.1, "brapi"), (item.Data.VacancyPct, item.Checks["vacancyPct"].Selected));
        Assert.Equal((10.1, "brapi"), (item.Position("BTLG11", null).Metrics["vacancyPct"].Value, item.Position("BTLG11", null).Metrics["vacancyPct"].Formula));
    }

    [Theory]
    [InlineData("2026-11", "2026-11-01", true)]
    [InlineData("2026-11", "2026-12-31", true)]
    [InlineData("2026-11", "2027-02-28", true)] // the last day of the third month after it
    [InlineData("2026-11", "2027-03-01", false)]
    [InlineData("2026-11", "2026-10-31", false)] // a month that has not begun
    [InlineData("2026-13", "2026-12-31", false)]
    [InlineData(null, "2026-12-31", false)]
    public void TheVacancyOfTheManagerLastsThreeMonths(string? month, string today, bool valid)
    {
        var read = FinancialVacancy.Of(1.1, month, Url, DateOnly.Parse(today));
        Assert.Equal(valid ? new(1.1, "2026-11", "2027-02-28", "manager_report", Url) : null, read);
    }

    [Fact]
    public void WithoutAValueInRangeOrADocumentThereIsNoVacancyOfTheManager()
    {
        var today = new DateOnly(2026, 12, 31);
        Assert.Null(FinancialVacancy.Of(null, "2026-11", Url, today));
        Assert.Null(FinancialVacancy.Of(101, "2026-11", Url, today));
        Assert.Null(FinancialVacancy.Of(1, "2026-11", " ", today));
        Assert.Equal(0, FinancialVacancy.Of(0, "2026-11", Url, today)!.ValuePct);
    }

    [Fact]
    public void TheYieldThatIsMissingComesFromTheReadingOfTheFundWithItsDate()
    {
        // No collection, an old one that gave way to the own calculation, and a collection without the yield.
        foreach (var item in new[] { Answer(null, Own(("pvp", 1))), Answer(None with { DividendYieldPct = 5 }, Own(("pvp", 1)), Now.AddDays(-2)), Answer(None with { Pvp = 1 }, null) })
        {
            Assert.Null(item!.Data.DividendYieldPct);
            var read = ConsolidatedMarket.WithFundYield(item, "TEST11", Fund(), null)!;
            Assert.Equal((9.9, 1), (read.Data.DividendYieldPct, read.Data.Pvp));
            Assert.Equal(("brapi", "single"), (read.Checks["dividendYieldPct"].Selected, read.Checks["dividendYieldPct"].Status));
            Assert.Equal(new("brapi", "2026-12-30", Now), read.DividendYieldOrigin);
            Assert.StartsWith("brapi", read.Origin);
            Assert.False(item.Checks.ContainsKey("dividendYieldPct"));
        }
    }

    [Fact]
    public void TheYieldThatIsThereTurnedOffOrOfAnotherFundIsNotTouched()
    {
        var there = Answer(None with { DividendYieldPct = 5 }, null)!;
        Assert.Same(there, ConsolidatedMarket.WithFundYield(there, "TEST11", Fund(), null));
        // Old, and still the one of the provider: it leaves with "stale".
        var old = Answer(None with { DividendYieldPct = 5 }, null, Now.AddDays(-2))!;
        Assert.Same(old, ConsolidatedMarket.WithFundYield(old, "TEST11", Fund(), null));
        var absent = Answer(None with { Pvp = 1 }, null)!;
        Assert.Same(absent, ConsolidatedMarket.WithFundYield(absent, "TEST11", Fund(), "dy12m"));
        Assert.Same(absent, ConsolidatedMarket.WithFundYield(absent, "TEST11", Fund(cnpj: "33000167000101"), null));
        Assert.Same(absent, ConsolidatedMarket.WithFundYield(absent, "TEST11", Fund(null), null));
        Assert.Same(absent, ConsolidatedMarket.WithFundYield(absent, "TEST11", null, null));
        Assert.Null(ConsolidatedMarket.WithFundYield(null, "TEST11", Fund(null), null));
        // Zero is a yield.
        Assert.Equal(0, ConsolidatedMarket.WithFundYield(absent, "TEST11", Fund(0), null)!.Data.DividendYieldPct);
    }

    [Fact]
    public void TheAnswerSaysWhyTheProviderIsNotThere()
    {
        Assert.Equal(["brapi", "brapi_not_collected"], Answer(null, Own(("pvp", 1)), missing: ConsolidatedMarket.NotCollected)!.Unavailable);
        Assert.Equal(["brapi", "brapi_not_listed"], Answer(null, Own(("pvp", 1)), missing: ConsolidatedMarket.NotListed)!.Unavailable);
        Assert.Equal(["brapi_stale"], Answer(None with { Pvp = 1 }, Own(("pvp", 1)), Now.AddDays(-2))!.Unavailable);
        Assert.Empty(Answer(None with { Pvp = 1 }, null)!.Unavailable);
    }

    [Fact]
    public void TheNewFieldsAreInTheContractOnlyWhenTheyHaveAValue()
    {
        var item = Answer(None with { DividendYieldPct = 5 }, null)!;
        JsonElement Body(ConsolidatedMarket m) => JsonSerializer.SerializeToElement(new ConsolidatedFundamentalsResponse("TEST11", m, Now), JsonSerializerOptions.Web);
        Assert.False(Body(item).TryGetProperty("financialVacancy", out _));
        Assert.False(Body(item).TryGetProperty("dividendYieldOrigin", out _));
        var full = Body(ConsolidatedMarket.WithFundYield(Answer(None with { VacancyPct = 10.1 }, null), "TEST11", Fund(), null)! with
        { FinancialVacancy = FinancialVacancy.Of(1.1, "2026-11", Url, new(2026, 12, 31)) });
        Assert.Equal(10.1, full.GetProperty("fundamentals").GetProperty("vacancyPct").GetDouble());
        Assert.Equal($$"""{"valuePct":1.1,"referenceMonth":"2026-11","validUntil":"2027-02-28","source":"manager_report","document":"{{Url}}"}""",
            full.GetProperty("financialVacancy").GetRawText());
        Assert.Equal("2026-12-30", full.GetProperty("dividendYieldOrigin").GetProperty("referenceDate").GetString());
    }
}
